# Furuyoni Digital 录像工具

**看高手怎么打，复盘自己的对局。** 《桜降る代に決闘を Digital》（Furuyoni Digital，Steam）的录像 mod。

[![最新版本](https://img.shields.io/github/v/release/lantern-forge/furuyoni-replay-tools?label=%E6%9C%80%E6%96%B0%E7%89%88%E6%9C%AC)](../../releases/latest)
[![下载次数](https://img.shields.io/github/downloads/lantern-forge/furuyoni-replay-tools/total?label=%E4%B8%8B%E8%BD%BD)](../../releases)

### [⬇ 下载最新版](../../releases/latest)　·　一键安装　·　一键卸载

![主菜单](docs/images/menu.webp)

装好后主菜单左下角多一个「录像库」，按 **F9** 打开录像采集。

## 观战：阵容一目了然，选好视角直接进房

| 正在进行的比赛 | 右键选择视角 |
|:-:|:-:|
| ![观战列表](docs/images/rooms.png) | ![选择视角](docs/images/pick-side.png) |

- **左键**：后台观战，不占画面，结束自动保存。
- **右键**：选一方视角，进房在画面上看。
- **批量采集**：设好赛季 / 卡池 / 规则 / 段位，自动观战所有符合条件的比赛。

## 录像库：阵容、胜负、完整牌组

![录像库](docs/images/library.webp)

全部录像都在（不止最近 100 个），可按女神、赛季、卡池、段位、玩家名筛选，收藏、写备注。鼠标悬停看卡面：

![卡面放大](docs/images/card-zoom.webp)

## 回放控制条：像看视频一样复盘

![回放控制条](docs/images/controls.webp)

单步前进 / 后退、跳回合、拖进度条、切换视角，鼠标移到进度条上可直接跳到某一步。
快捷键：空格 播放/暂停，←/→ 单步，↑/↓ 跳回合。

> 非官方 mod，与游戏开发 / 发行方无关。

<details>
<summary><b>English</b></summary>

A replay mod for **Furuyoni Digital** (桜降る代に決闘を Digital / Sakura Arms) on Steam:
auto-spectate and save live matches, a live match list with pick/ban lineups (right-click to spectate either side),
a replay library with decks and filters, and a replay control bar (step, seek, switch perspective).

**Install**: download the installer zip from [Releases](../../releases/latest), close the game, run `安装或更新.bat`. Press **F9** in game. UI is in Chinese.

</details>

## 安装
1. 在 [Releases](../../releases) 页面下载 `FuruyoniReplayCapture-v*-installer.zip`，解压到任意位置（桌面也行）。
2. **关闭游戏**，双击 **`安装或更新.bat`**，等它跑完（第一次大约 1~2 分钟）。
   - 会自动找到 Steam 里的游戏目录，找不到时会弹窗让你选（Steam 里右键游戏 → 管理 → 浏览本地文件）。
   - 第一次安装需要联网下载一个约 2MB 的文件。
   - 不需要另外安装 .NET 或其他软件。
3. 启动游戏，主菜单左下角出现「录像库」按钮就说明装好了；按 **F9** 打开控制面板。

## 游戏更新以后 / 升级 mod
- 游戏更新后如果**启动几秒就闪退**，或者 mod 不见了：关闭游戏，再双击一次 `安装或更新.bat`。
- 升级 mod：下载新版本的压缩包，双击里面的 `安装或更新.bat`。收藏、备注、段位记录都会保留。

## 卸载
双击 `卸载.bat`，选择：
- `1` 只删除录像工具（保留 BepInEx，适合还装了别的 mod）；
- `2` 连 BepInEx 一起删除，游戏完全恢复原样。

收藏/备注/段位记录可以选择保留，下次安装时自动恢复。游戏自己的录像文件不会被删除。

## 数据存放在哪里
- 录像文件：`游戏目录\replay\`（和游戏自己保存的录像在一起）
- 收藏、备注、段位记录：`游戏目录\BepInEx\config\FuruyoniReplayCapture\`
- 设置：`游戏目录\BepInEx\config\local.furuyoni.replaycapture.cfg`（大部分设置在 F9 面板里就能改）
- 日志：`游戏目录\BepInEx\LogOutput.log`

## 常见问题
- **杀毒软件报毒**：mod 加载器 BepInEx 通过游戏目录里的 `winhttp.dll` 加载 mod，部分杀毒软件会误报，请添加信任。
- **双击 .bat 窗口一闪而过 / 提示无法运行脚本**：右键 `安装或更新.bat` → 以管理员身份运行；或者把解压出来的文件夹移到桌面再试。
- **安装出错**：窗口会停住显示原因，截图后到 [Issues](../../issues) 反馈。
- **没有段位**：段位是从大厅数据里记下来的，装 mod 之前的录像没有段位记录。
- **启动游戏时闪过一个黑色窗口**：那是 mod 加载器的日志窗口，mod 加载完会自动隐藏，不用管它。

## 使用的第三方组件
[BepInEx](https://github.com/BepInEx/BepInEx)（LGPL-2.1）、[Il2CppDumper](https://github.com/Perfare/Il2CppDumper)（MIT）、
[Il2CppInterop](https://github.com/BepInEx/Il2CppInterop)（LGPL-3.0）、.NET 运行时（MIT）。
安装包里附有 `THIRD-PARTY-NOTICES.txt`。
