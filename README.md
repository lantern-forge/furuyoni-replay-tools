# 散樱乱武Steam版 录像&回放工具

[![最新版本](https://img.shields.io/github/v/release/lantern-forge/furuyoni-replay-tools?label=%E6%9C%80%E6%96%B0%E7%89%88%E6%9C%AC)](../../releases/latest)
[![下载次数](https://img.shields.io/github/downloads/lantern-forge/furuyoni-replay-tools/total?label=%E4%B8%8B%E8%BD%BD)](../../releases)

### [⬇ 下载最新版](../../releases/latest)

![主菜单](docs/images/menu.webp)

装好后主菜单左下角出现「录像库」，点击打开mod页面(或按 **F9**)。

## 观战：显示3pick1ban阵容，可按规则筛选

| 正在进行的比赛 | 右键选择视角 |
|:-:|:-:|
| ![观战列表](docs/images/rooms.png) | ![选择视角](docs/images/pick-side.png) |

- **左键**：后台抓取，结束自动保存录像。
- **右键**：选择视角并观战。
- **批量采集**：后台自动持续抓取所有符合条件的比赛录像。

## 录像库：提供完整直观的信息

左侧列出所有录像，可按女神、赛季、卡池、段位筛选，收藏、写备注。

![录像库](docs/images/library.webp)

鼠标悬停可查看卡面详情：

![卡面放大](docs/images/card-zoom.webp)

## 回放控制

![回放控制条](docs/images/controls.webp)

支持单步前进/后退，可拖动进度条，切换视角，悬浮栏显示当前回合简要记录。
快捷键：空格 播放/暂停，←/→ 单步，↑/↓ 跳回合。

> 非官方mod，与游戏开发/发行方无关，借助AI开发，风险自负。

<details>
<summary><b>English</b></summary>

A replay mod for **Furuyoni Digital** (Sakura Arms) on Steam:
auto-spectate and save live matches, a live match list with pick/ban lineups (right-click to spectate either side),
a replay library with decks and filters, and a replay control bar (step, seek, switch perspective).

**Install**: download the installer zip from [Releases](../../releases/latest), close the game, run `安装或更新.bat`. Press **F9** in game. UI is in Chinese.

</details>

## 安装
1. 在 [Releases](../../releases) 页面下载 `FuruyoniReplayCapture-v*-installer.zip`，解压到任意位置。
2. **关闭游戏**，双击 **`安装或更新.bat`**，等待运行完毕。
   - 自动找到 Steam 里的游戏目录，找不到时弹窗选择（Steam库中右键游戏 → 管理 → 浏览本地文件）。
   - 第一次安装需要联网下载约2MB文件。
3. 启动游戏，主菜单左下角出现「录像库」按钮，点击或按 **F9** 打开控制面板。

## 游戏更新以后 / 升级 mod
- 游戏更新后如果闪退或mod消失：关闭游戏，重新双击一次 `安装或更新.bat`。
- 升级 mod：下载新版本的压缩包，双击里面的 `安装或更新.bat`。收藏、备注、段位记录都会保留。

## 卸载
双击 `卸载.bat`，选择：
- `1` 只删除录像工具；
- `2` 连 BepInEx 一起删除，游戏完全恢复原样。

收藏/备注/段位记录可以选择保留，下次安装时自动恢复。游戏自己的录像文件不会被删除。

## 数据保存路径
- 录像文件：`游戏目录\replay\`
- 收藏、备注、段位记录：`游戏目录\BepInEx\config\FuruyoniReplayCapture\`

## 常见问题
- **杀毒软件报毒**：mod 加载器 BepInEx 通过游戏目录里的 `winhttp.dll` 加载 mod，部分杀毒软件会误报，请添加信任。
- **双击 .bat 闪退 / 提示无法运行脚本**：右键 `安装或更新.bat` → 以管理员身份运行。
- **没有段位**：段位是从大厅数据里记下来的，装 mod 之前的录像没有段位记录。

## 使用的第三方组件
[BepInEx](https://github.com/BepInEx/BepInEx)（LGPL-2.1）、[Il2CppDumper](https://github.com/Perfare/Il2CppDumper)（MIT）、
[Il2CppInterop](https://github.com/BepInEx/Il2CppInterop)（LGPL-3.0）、.NET 运行时（MIT）。
