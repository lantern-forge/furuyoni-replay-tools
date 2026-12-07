// Disassemble an il2cpp method and annotate call targets / metadata refs using Il2CppDumper's script.json.
// Usage: Disasm <GameAssembly.dll> <script.json> <name-substring or 0xRVA> [maxBytes]
using System; using System.Collections.Generic; using System.IO; using System.Linq; using System.Text.Json;
using System.Reflection.PortableExecutable; using Iced.Intel;

var (dll, json, query) = (args[0], args[1], args[2]);
int maxBytes = args.Length > 3 ? int.Parse(args[3]) : 0x1000;
const ulong ImageBase = 0x180000000;
var names = new Dictionary<ulong, string>(); var meta = new Dictionary<ulong, string>();
var cache = Path.ChangeExtension(json, ".idx.tsv");
if (File.Exists(cache)) foreach (var l in File.ReadLines(cache)) { var p = l.Split('\t'); (p[0] == "M" ? names : meta)[ulong.Parse(p[1])] = p[2]; }
else {
  using var doc = JsonDocument.Parse(File.OpenRead(json));
  foreach (var m in doc.RootElement.GetProperty("ScriptMethod").EnumerateArray()) names[m.GetProperty("Address").GetUInt64()] = m.GetProperty("Name").GetString();
  foreach (var key in new[] { "ScriptMetadata", "ScriptMetadataMethod" })
    if (doc.RootElement.TryGetProperty(key, out var arr)) foreach (var m in arr.EnumerateArray()) meta[m.GetProperty("Address").GetUInt64()] = m.GetProperty("Name").GetString();
  if (doc.RootElement.TryGetProperty("ScriptString", out var ss)) foreach (var m in ss.EnumerateArray()) meta[m.GetProperty("Address").GetUInt64()] = "\"" + m.GetProperty("Value").GetString().Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ') + "\"";
  using var w = new StreamWriter(cache);
  foreach (var kv in names) w.WriteLine($"M\t{kv.Key}\t{kv.Value}");
  foreach (var kv in meta) w.WriteLine($"D\t{kv.Key}\t{kv.Value}");
}
var sorted = names.Keys.OrderBy(x => x).ToArray();
List<ulong> targets = query.StartsWith("0x") ? new() { Convert.ToUInt64(query, 16) } : names.Where(kv => kv.Value.Contains(query)).Select(kv => kv.Key).ToList();
var bytes = File.ReadAllBytes(dll); var pe = new PEReader(new MemoryStream(bytes));
int RvaToOff(ulong rva) { foreach (var s in pe.PEHeaders.SectionHeaders) if (rva >= (ulong)s.VirtualAddress && rva < (ulong)(s.VirtualAddress + s.VirtualSize)) return (int)(rva - (ulong)s.VirtualAddress) + s.PointerToRawData; return -1; }
foreach (var rva in targets.Take(args.Length > 4 ? int.Parse(args[4]) : 8)) {
  int idx = Array.BinarySearch(sorted, rva); ulong end = idx >= 0 && idx + 1 < sorted.Length ? sorted[idx + 1] : rva + (ulong)maxBytes;
  int len = (int)Math.Min(end - rva, (ulong)maxBytes); int off = RvaToOff(rva);
  Console.WriteLine($"===== {(names.TryGetValue(rva, out var nm) ? nm : "?")} RVA 0x{rva:X} len {len}");
  var dec = Iced.Intel.Decoder.Create(64, new ByteArrayCodeReader(bytes, off, len)); dec.IP = ImageBase + rva;
  var fmt = new IntelFormatter(); var sb = new StringOutput();
  while (dec.IP < ImageBase + rva + (ulong)len) {
    var ins = dec.Decode(); fmt.Format(ins, sb); var text = sb.ToStringAndReset(); string note = "";
    if (ins.IsCallNear || ins.IsJmpNear) { var t = ins.NearBranchTarget - ImageBase; if (names.TryGetValue(t, out var n)) note = n; }
    if (ins.IsIPRelativeMemoryOperand) { var a = ins.IPRelativeMemoryAddress - ImageBase; if (meta.TryGetValue(a, out var n)) note = n; else if (names.TryGetValue(a, out var n2)) note = n2; }
    Console.WriteLine($"  {ins.IP - ImageBase:X8}  {text,-50} {(note != "" ? "; " + note : "")}");
    if (ins.Mnemonic == Mnemonic.Int3) break;
  }
}
