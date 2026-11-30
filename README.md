# Original Dialog Window

一个只显示自身、不带任何功能的 FFXIV 原生窗口(Dalamud 插件)。

- 插件名：Original Dialog Window
- 作者：Noidontwantowork
- 主界面命令：`/odw`

## 下载

编译好的插件包在 [Releases](https://github.com/noidontwantowork/OriginalDialogWindow/releases/latest)：`OriginalDialogWindow.zip`，解压到 Dalamud 的插件目录后即可加载。

## 用法

主界面里有两个控件：

1. `显示原生窗口` 开关：打开后显示原生窗口，关闭后隐藏。这是唯一能关掉该窗口的途径。
2. `将原生窗口移到屏幕正中` 按钮：把窗口移回当前游戏画面正中央。

原生窗口使用 KamiToolKit 的 `NativeAddon` / `WindowNode` 构建，与游戏原生对话框共用同一套主题、标题栏和关闭按钮外观。

## 行为约束

- 窗口不会响应游戏的隐藏窗口键(`Del`)：`AtkUnitBase.IgnoreUIDisplayMode` 在 `OnSetup` 与 `OnUpdate` 中持续置为 `true`。
- 窗口不会响应关闭窗口键(`Esc`)、关闭按钮、`CloseAll`、界面隐藏：`AddonCloseGuard` 挂接了引擎静态虚表 `AtkUnitBase.StaticVirtualTablePointer->Close` 与 `->Hide`，只对本插件的 addon(`ODWNoticeWindow`)拦截，其他 addon 原样放行。同时 `DisableUnfocusedCloseOnEsc`、`DisableCloseOnLoadScreen` 置为 `true` 作为第二层保险。
- 窗口可拖到游戏画面之外：`DisableClamping = true`(KamiToolKit 默认值)且 `OpenInBounds = false`，位置不会被钳制回屏幕内。
- 整个面板都能按住拖动，且拖动区比窗口四周各多出 25% 窗口长宽：拖动由插件自己实现，见下节。

### 拖动是怎么做的

引擎自带的窗口拖动**没法**把命中区扩到面板之外。实测六轮，改的东西和结果对不上：

| 轮次 | 改动 | 看到的拖动区 |
| --- | --- | --- |
| 1 | 根碰撞节点 `270×150 @(-45,-25)` | 面板大小，整体左上平移（左上外扩、右下内缩） |
| 2 | addon 放大到 `270×150`，面板缩小居中 | 比面板还略小 |
| 3 | 渐变层 `270×150 @(-45,-25)`，alpha 0 | 无变化 |
| 4 | 同上，alpha 0.01 | 无变化 |
| 5 | addon `278×166`，碰撞节点铺满，渐变层铺满内圈，面板居中 | 无变化 |
| 6 | 同上，渐变层 alpha 255（验证是否渲染） | **连光晕都没出现**，无变化 |

第 6 轮是关键：`WindowNode.BackgroundImageNode` 在这个 addon 里根本不参与渲染，自然也不会是命中判定的载体。三次"拖动区跟着图层位置走"的变化其实都来自根碰撞节点的位置，尺寸差异则由可见背景的范围解释。也就是说，**引擎的拖动判定区就等于窗口当前可见的那块面板**，从外部改不了。

所以拖动改由插件接管：

- `Windows/DragAreaOverlay.cs` 是一层不可见 ImGui 窗口(`NoBackground`、`NoDecoration`、`NoMove`、不可缩放)，矩形每帧跟随原生窗口，范围是**面板四周各外扩 25% 面板长宽**。
- 在覆盖层上按下左键即进入拖动：记录起始鼠标位置与窗口位置，之后按鼠标位移改窗口位置，松开时落盘。拖动期间用 `ImGui.SetNextFrameWantCaptureMouse(true)` 保持鼠标捕获，鼠标移出覆盖层也不会漏给游戏转镜头。
- 原生窗口的 `AtkUnitBase.Flags1A3` bit6(`DisableWindowCollisionInteraction`)在 `OnSetup` 与 `OnUpdate` 里持续置位，关掉引擎自己的窗口拖动与碰撞交互，避免两套拖动互相打架。
- 坐标换算：`AtkStage.ScreenSize`(游戏 UI 坐标)与 `ImGui.GetIO().DisplaySize`(像素)相除得到比例，界面缩放不是 100% 时拖动速度才不会偏。
- 覆盖层在主界面之前加入 `WindowSystem`，主界面绘制在上层，两者重叠时点击归主界面。

`NoticeWindow` 的 addon 尺寸与面板尺寸一致(`PanelSize` = 180×100)，配置里存的就是窗口左上角坐标，不再需要偏移换算。

### 开关为什么不销毁窗口

KamiToolKit 的 `NativeAddon.Open()` 在 `InternalAddon != null` 时直接跳过分配，而 addon 的 `Destructor` 只有在 deleting destructor 分支才会把该字段置空。如果开关走 `Close()` 销毁窗口，字段会变成悬空指针，之后再 `Open()` 就永远命中"已经打开"分支，窗口再也出不来。

所以开关只切换显示状态：关闭时放行一次 `Hide`（`AddonCloseGuard.AllowHide`），随后的 `Close` 仍被拦住，addon 实例保留；重新打开时直接 `Show`。

## 场景切换后窗口自己回来

返回主菜单、选择角色、超域旅行这类操作会让引擎把整个 UI 系统重建一遍，先前的 addon 被直接销毁，KamiToolKit 内部的 addon 指针却不会跟着清空——于是 `Open()` 会一直命中"已经打开"分支，无论开关还是居中按钮都救不回来。

处理方式：

- `NoticeWindow.IsOperational` 反映 addon 是否仍由插件持有（`OnSetup` 赋值、`OnFinalize` 清空）。
- `Plugin` 在 `Framework.Update` 里盯着它：一旦失效、且 `IClientState.IsLoggedIn`、且持续 2 秒仍未恢复，就丢弃旧实例并新建一个 `NoticeWindow`——新实例内部指针为 `null`，`Open()` 才会真正重新分配。
- 丢弃走 `NoticeWindow.Discard()`：只把对象从 KamiToolKit 的静态注册表里摘掉，绝不调用 `Dispose()`，因为那会对已销毁的 addon 调 `Close()`。
- 开关打开时若发现 addon 已失效，也会先重建再显示，不必重载插件。

`AddonCloseGuard` 也因此改成插件级单例（钩子挂在引擎静态虚表上，与 addon 实例无关），重建窗口时不会重复挂钩子。

## 位置记忆

- 窗口位置写入插件配置(`HasNativeWindowPosition` / `NativeWindowX` / `NativeWindowY`)。
- 拖动过程中每帧把新位置写进内存里的配置对象，停下约 500 ms 后落盘；开关关闭、插件卸载时立即落盘。
- 下次打开窗口（含重新加载插件）时在 `OnSetup` 里恢复该位置，配合 `DisableClamping`，即使位置在屏幕外也会原样恢复。

## 构建

```powershell
dotnet build -c Release
```

产物在 `bin/Release`，其中 `OriginalDialogWindow.dll`、`OriginalDialogWindow.json`、`KamiToolKit.dll`、`SixLabors.ImageSharp.dll` 与 `Assets`(KamiToolKit 贴图，仅色盘类节点使用)即为可加载的插件目录内容。

## 依赖

- `Dalamud.CN.NET.Sdk/15.0.0`(net10.0-windows，API 15)
- `KamiToolKit` 1.1.2
