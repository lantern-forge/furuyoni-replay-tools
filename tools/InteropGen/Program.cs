// Generates BepInEx interop assemblies from Il2CppDumper dummy DLLs.
// Workaround for BepInEx's built-in Cpp2IL failing on nested-array attribute arguments.
// Usage: InteropGen <dummyDllDir> <outputDir> <unityLibsDir> <GameAssembly.dll>
using System;
using System.IO;
using System.Linq;
using AsmResolver.DotNet;
using Il2CppInterop.Generator;
using Il2CppInterop.Generator.Runners;

if (args.Length < 4) { Console.WriteLine("Usage: InteropGen <dummyDllDir> <outputDir> <unityLibsDir> <GameAssembly.dll>"); return 1; }
var (dummyDir, outDir, unityLibs, gameAsm) = (args[0], args[1], args[2], args[3]);

var source = Directory.GetFiles(dummyDir, "*.dll")
    .Where(f => Path.GetFileName(f) != "Il2CppDummyDll.dll")
    .Select(f => AssemblyDefinition.FromFile(f))
    .ToList();
Console.WriteLine($"Loaded {source.Count} dummy assemblies.");

Directory.CreateDirectory(outDir);
var opts = new GeneratorOptions
{
    GameAssemblyPath = gameAsm,
    Source = source,
    OutputDir = outDir,
    UnityBaseLibsDir = unityLibs,
    Parallel = true,
    Il2CppPrefixMode = GeneratorOptions.PrefixMode.OptOut,
};
var sw = System.Diagnostics.Stopwatch.StartNew();
Il2CppInteropGenerator.Create(opts).AddInteropAssemblyGenerator().Run();
Console.WriteLine($"Done in {sw.Elapsed.TotalSeconds:F1}s -> {outDir}");
return 0;
