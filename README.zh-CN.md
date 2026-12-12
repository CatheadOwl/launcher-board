# launcher-board(中文说明)

launcher-board 把一个装满启动脚本的文件夹变成可视化控制面板:**分组**整理你的脚本(workflow),在 Windows 与 macOS 的托盘应用里**一键启动**,并用实时状态灯**盯住**每个服务是否真的起来了(端口在听 / 进程在 / 命令行匹配)。

![launcher-board 面板:条目按 workflow 分组,每条带一个状态灯](screenshot.png)

English documentation: [README.md](README.md)。

## 它怎么工作

- **清单一份,住自己 home。** 条目写在 `%USERPROFILE%\.launcher-board\launchers.toml`(Windows)或 `~/.launcher-board/launchers.toml`(macOS)——每主机一份,不入仓库。起步:把 [`launchers.sample.toml`](launchers.sample.toml) 复制到该路径再修改(找不到清单时应用会提示这个位置)。
- **分组 = workflow。** 每个 `[[groups]]` 同时渲染成托盘子菜单和面板分组;条目一键启动。
- **状态灯。** 每个条目可声明一个存活探针,面板隔几秒轮询一次:`●` 在跑、`○` 停、`◌` 未配探针。
- **关窗即停。** 条目在各自的窗口里跑——Windows 是控制台窗口,macOS 是 Terminal 窗口;关窗即停条目。面板点关闭只是缩回托盘,真退出在托盘菜单。

## 安装

**便携下载包**——从 GitHub Releases 下载产物,解包到任意目录后运行。应用住托盘(macOS 上住菜单栏):

| 产物 | 适用 |
|---|---|
| `launcher-board-<version>-win-x64.zip` | 自包含——无需安装 .NET;首次启动见 [Windows](#windows) |
| `launcher-board-<version>-win-x64-framework-dependent.zip` | 更小——需 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0);首次启动见 [Windows](#windows) |
| `launcher-board-<version>-osx-arm64.tar.gz` | Apple Silicon 的 Mac——自包含的 `launcher-board.app`,见 [macOS](#macos) |

Windows 10/11 x64;macOS 14 及以上(Apple Silicon)。从源码构建需 .NET 11 SDK,`global.json` 定了最低版本(应用本体面向 .NET 10 运行时):

```sh
dotnet run build/release.cs   # 出发行产物(与 Releases 同物),落 dist/
```

打包配方单源在 `build/release.cs`——自包含与需运行时两种单文件 exe 形态、以及 macOS 的 app bundle,与 Releases 产物同一条管线出来;在克隆根运行。Releases 上的产物由[发布工作流](https://github.com/CatheadOwl/launcher-board/blob/main/.github/workflows/release.yml)在打了 tag 的提交上跑这同一份脚本产出。产物名里的版本取自 `src/LauncherBoard/LauncherBoard.csproj`,发布 tag 就是 `v` 加这个版本号。

### Windows

可执行文件没有签名。Microsoft Defender SmartScreen 在程序启动前先查它的信誉,而未签名的程序每个版本都从零开始,所以刚下载的那份启动时会被**「Windows 已保护你的电脑」**(英文系统上是 *Windows protected your PC*)拦下。这表示 Windows 还没有这个程序的信誉记录,不代表下载坏了。

要继续启动(仅对从本仓 Releases 下载的那份),点**「更多信息」**,再点**「仍要运行」**(*More info* → *Run anyway*)。Windows 会记住这一份:它去掉文件上的下载标记,之后启动不再拦。按[微软的说法](https://learn.microsoft.com/zh-cn/windows/apps/package-and-deploy/smartscreen-reputation),一个版本要有足够的下载历史,提示才会消失(可能要数周、几百次干净安装),而每个新版本都从头再来。企业策略可以禁止继续运行;开着「智能应用控制」(Smart App Control)的 Windows 11 会直接拦截还没有信誉的未签名程序。

如果是别的程序替你启动它(实测于 PowerShell 的 `Start-Process`),看到的会是更老的另一个警告框 *Open File - Security Warning*:发布者未知,按钮是运行和取消,而且每次启动都会再问,直到文件被解除锁定。

### macOS

应用以 `launcher-board.app` 的形式装在一个 tar 包里,未公证,也没有开发者证书签名(可执行文件至多带着构建时得到的 ad-hoc 签名),所以安装步骤的最后是在你的 Mac 上签一次。下载之后:

1. 解包。tar 保得住执行位,Windows 上写出的 zip 保不住:

   ```sh
   tar xzf launcher-board-<version>-osx-arm64.tar.gz
   ```

2. 把 `launcher-board.app` 挪到它以后一直待的地方(`/Applications` 即可)。开机自启记下的是应用当时运行所在的路径,所以先挪好再开自启。
3. 去掉下载标记。带着标记的副本,macOS 会弹「“launcher-board”已损坏,无法打开」,而且不给放行的入口——这一步省不掉:

   ```sh
   xattr -dr com.apple.quarantine launcher-board.app
   ```

4. 在你的 Mac 上签名。这是 ad-hoc 签名,只告诉 macOS「这个 bundle 是完整的」;Apple Silicon 的内核拒绝运行未签名的应用:

   ```sh
   codesign --force --deep --sign - launcher-board.app
   ```

5. 打开它(`open launcher-board.app`,或在访达里双击)。

macOS 上的不同之处:

- **启动后没有 Dock 图标、没有窗口。** 应用住菜单栏。点菜单栏图标,选**「打开面板」**——它是第一项。应用在跑的时候再「打开」它不会起第二份,要走菜单栏图标。退出是该菜单的最后一项。
- **条目在 Terminal 窗口里跑。** 关窗即停条目(条目还在跑时 Terminal 会让你确认一下)。
- **能指向的脚本:**`.sh`、`.command`、`.py`、`.js`、`.mjs`、`.cjs`,或者 `run` + `args` 写一行命令。Windows 专属类型(`.bat`、`.cmd`、`.lnk`、`.exe`、`.ps1`)会被明确拒绝。条目经登录 shell 启动,拿到的是 `~/.zprofile` 里拼出来的 `PATH`;只在 `~/.zshrc` 里初始化的工具(nvm、pyenv)找不到。给 `new` 或 `edit --args` 的一行命令仍按 Windows 规则拆词:用双引号,单引号只是普通字符。
- **macOS 上没有:**内嵌终端、启动托管、系统通知。它们的入口保持可见但禁用,并写明原因。
- **图标目前画成占位框**;文字不受影响。
- **在显示器亮着的时候启动应用。** 显示器睡着时启动会崩,重新启动即可。
- **CLI 就是 bundle 里的可执行文件:**`/Applications/launcher-board.app/Contents/MacOS/launcher-board`。常用就做个别名。

## 写条目

条目两种写法:指向文件(按扩展名自动选启动方式:`.bat`/`.cmd`/`.lnk`/`.exe`/`.py`/`.ps1`/`.mjs`/`.js`,macOS 上是 `.sh`/`.command`/`.py`/`.js`/`.mjs`/`.cjs`),或显式命令行(`run` + `args`)。路径用 TOML 单引号字面量,反斜杠不转义:

```toml
[[groups]]
name = "web"

  [[groups.items]]
  name = "dashboard"
  desc = "Local web dashboard on port 8080."
  file = 'C:/Users/me/Desktop/launchers/start-dashboard.cmd'
  status = { port = 8080 }          # 状态灯:8080 端口是否在听

  [[groups.items]]
  name = "cli helper"
  run = "npx"
  args = ['example-cli-helper']     # 显式命令行(逃生门)
```

条目可选字段:`cwd`(缺省 = 脚本所在目录,与双击一致)、`env`(增量环境变量)、`title`(新窗口标题)、`enabled = false`(隐藏但保留)。存活探针三选一(行内表):`{ port = 8080 }`、`{ process = "app.exe" }`(macOS 上写 `process = "node"`,进程名不带 `.exe`)、或同名进程多开时用 `{ name = "node.exe", cmdline = "gateway.mjs" }`。

改完清单保存即可,几秒内生效——热载,不重启。旧的 `launchers.yaml` 首次启动自动转成 TOML(原档留 `.bak`,注释需手工搬回)。

偏好便携部署的话,把 `launchers.toml` 放在 exe 旁边即可,它会优先于 home 那份。

## 内嵌终端与启动托管

普通「启动 + 盯灯」之上还有两个可选行为,仅 Windows——macOS 上两者都没有,入口保持禁用并写明原因:

- **内嵌终端**——卡片可以把终端直接嵌进面板(ConPTY),长跑任务的输出不再漂在浮动窗口里。每张卡片可独立切换;清单可声明缺省。
- **启动托管**——声明为托管条目后:板面启动时它跟着启动;崩了按限流器自动重启(崩溃循环转不起来);板面退出时整棵子树硬杀:

  ```toml
  hosting = { mode = "session" }
  # 可选:after = ["other-entry"]  delay = 5  restart = { window = 60, max = 3 }
  ```

## CLI(给脚本与 agent)

同一套核心有无头 CLI 面:输出稳定英文、退出码惯例(0 成功 / 1 拒绝 / 2 用法):

```
launcher-board register <file> --group <g> [--name n] [--desc d] [--in-place]
launcher-board new "<命令行>" --group <g> [--name n] [--desc d]
launcher-board list
launcher-board edit <group/name> [--name n] [--desc d] [--group g] [--run ... --args ... --env K=V ...]
launcher-board delete <group/name> [--purge-script]
launcher-board hosting start|stop|restart <group/name>
```

条目 id 就是 `list` 打出来的 `group/name` 形。hosting 动词族转发给在跑的板面实例——板面不在跑就 exit 1 拒绝,不会自己拉起进程(托管进程归板面所有,一次性进程持有不了)。写路径与 UI 走同一个注释保真引擎、原子落盘;在跑的面板热载自动跟上。根级 `--help` / `-h` / `--version` 同样走无头面(`--version` 打印版本号与构建所用提交)。

典型 agent 回路:`launcher-board new "python serve.py --port 8080" --group web --desc "dev server"` → `launcher-board list` → 完事;面板热载跟上。`--profile <p>` 可按档隔离(settings、scripts 库、manifest、托管管道全随档位 home)。

## 自测

二进制内置自测套件:`launcher-board --verify` 跑合成自测(不实弹启动),`launcher-board --live <组名/条目名>` 真启动一个条目盯探针翻转。两者面向开发检出——装好的副本没有仓库测试夹具,`--verify` 按设计报两处 fixture 失败并干净退出,不是故障。

## issue 与 pull request

欢迎提 [issue](https://github.com/CatheadOwl/launcher-board/issues) 报 bug、提需求。本仓是私有源码树的发布投影——每次发布都用一个全新的提交替换 `main`——所以 pull request 无法合并;想改什么,请在 issue 里描述。

## 许可

[MIT](LICENSE)。分发包里随附组件的许可见 `THIRD-PARTY-NOTICES.txt`。
