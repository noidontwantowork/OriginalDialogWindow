using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Component.GUI;
using OriginalDialogWindow.Addons;

namespace OriginalDialogWindow.Windows;

/// <summary>
/// 盖在原生窗口及其四周的一层不可见 ImGui 窗口，用来接管窗口拖动。
/// </summary>
/// <remarks>
/// 引擎自带的拖动判定区就是窗口可见面板本身，没法从外部把命中区扩到面板之外，
/// 所以"面板四周各外扩 25% 都能按住拖动"这件事改由这里实现：
/// 覆盖层的矩形每帧跟随原生窗口，按住它任意位置就把原生窗口一起拖走。
/// <para/>
/// 原生窗口的 <c>Flags1A3</c> bit6 已经被关掉（见 <see cref="NoticeWindow"/>），
/// 两套拖动不会同时生效。
/// </remarks>
internal sealed class DragAreaOverlay : Window
{
    /// <summary>
    /// 覆盖层相对面板每一条边向外多出来的比例。
    /// </summary>
    private const float ExpandRatio = 0.25f;

    private const ImGuiWindowFlags OverlayFlags =
        ImGuiWindowFlags.NoTitleBar |
        ImGuiWindowFlags.NoResize |
        ImGuiWindowFlags.NoMove |
        ImGuiWindowFlags.NoScrollbar |
        ImGuiWindowFlags.NoScrollWithMouse |
        ImGuiWindowFlags.NoBackground |
        ImGuiWindowFlags.NoSavedSettings |
        ImGuiWindowFlags.NoBringToFrontOnFocus |
        ImGuiWindowFlags.NoFocusOnAppearing |
        ImGuiWindowFlags.NoNav |
        ImGuiWindowFlags.NoDecoration |
        ImGuiWindowFlags.NoCollapse;

    private readonly Plugin plugin;

    private bool dragging;
    private Vector2 dragStartMouse;
    private Vector2 dragStartPanel;
    private float uiScale = 1f;

    public DragAreaOverlay(Plugin plugin)
        : base("###OriginalDialogWindowDragArea", OverlayFlags)
    {
        this.plugin = plugin;
        this.IsOpen = false;
    }

    public override void Draw()
    {
        var notice = this.plugin.NoticeWindow;
        if (!notice.IsOperational || !notice.IsPanelVisible)
        {
            this.dragging = false;
            return;
        }

        if (!this.dragging)
        {
            if (!ImGui.IsWindowHovered() || !ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                return;

            this.dragging = true;
            this.dragStartMouse = ImGui.GetMousePos();
            this.dragStartPanel = notice.PanelPosition;
            ImGui.SetNextFrameWantCaptureMouse(true);
            return;
        }

        // 拖动过程中鼠标可能移出覆盖层，强制保持捕获，免得点击漏到游戏里转镜头。
        ImGui.SetNextFrameWantCaptureMouse(true);

        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            this.dragging = false;
            notice.FlushPosition();
            return;
        }

        var delta = (ImGui.GetMousePos() - this.dragStartMouse) / this.uiScale;
        notice.SetPanelPosition(this.dragStartPanel + delta);
    }

    /// <summary>
    /// 按原生窗口当前位置重算覆盖层矩形。每帧调用，值没变时 ImGui 侧也不会有额外开销。
    /// </summary>
    public void UpdateRect(Vector2 panelPosition)
    {
        this.uiScale = GetUiScale();

        var panelSize = NoticeWindow.PanelSize;
        var expand = panelSize * ExpandRatio;

        this.Position = (panelPosition - expand) * this.uiScale;
        this.PositionCondition = ImGuiCond.Always;

        this.Size = (panelSize + (expand * 2f)) * this.uiScale;
        this.SizeCondition = ImGuiCond.Always;
    }

    /// <summary>
    /// 游戏 UI 坐标到 ImGui 坐标的换算比例。
    /// </summary>
    /// <remarks>
    /// <c>AtkStage.ScreenSize</c> 与 ImGui 的 <c>DisplaySize</c> 在界面缩放 100% 时相等，
    /// 缩放 140% 时前者是逻辑尺寸、后者是像素尺寸，两者相除就是这个比例。
    /// 读不到时按 1 处理，最坏情况只是拖动速度跟着偏，不会拖不动。
    /// </remarks>
    private static unsafe float GetUiScale()
    {
        var stage = AtkStage.Instance();
        if (stage is null)
            return 1f;

        var screenSize = (Vector2)stage->ScreenSize;
        var displaySize = ImGui.GetIO().DisplaySize;

        if (screenSize.X <= 1f || screenSize.Y <= 1f || displaySize.X <= 1f)
            return 1f;

        return Math.Clamp(displaySize.X / screenSize.X, 0.25f, 4f);
    }
}
