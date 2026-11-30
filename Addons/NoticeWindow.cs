using System;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit;
using KamiToolKit.Nodes;
using Lumina.Text.ReadOnly;

namespace OriginalDialogWindow.Addons;

/// <summary>
/// 一个只有窗口外壳、没有任何功能的 FFXIV 原生窗口。
/// </summary>
/// <remarks>
/// 窗口实例从首次显示一直活到插件卸载，主界面的开关只切换显示状态：
/// 隐藏走 <see cref="AtkUnitBase.Hide"/> 且由 <see cref="AddonCloseGuard"/> 拦住随后的销毁，
/// 避免重复 <c>Open()</c> 撞上 KamiToolKit 的"已存在"分支而再也开不出来。
/// <para/>
/// addon 的外框尺寸与玩家看到的面板完全一致，窗口四周那圈额外的拖动区由
/// <see cref="Windows.DragAreaOverlay"/> 用 ImGui 覆盖层自己实现，
/// 引擎自带的窗口拖动交互则被 <c>Flags1A3</c> 的 bit6 关掉，避免两套拖动互相打架。
/// </remarks>
public sealed unsafe class NoticeWindow : NativeAddon
{
    public const string AddonInternalName = "ODWNoticeWindow";

    /// <summary>
    /// 玩家看到的窗口面板尺寸，同时也是 addon 尺寸。
    /// </summary>
    public static readonly Vector2 PanelSize = new(180f, 100f);

    /// <summary>
    /// 拖动结束后等待多久再把位置写进配置，避免拖拽过程中每帧落盘。
    /// </summary>
    private const double SavePositionDelayMilliseconds = 500d;

    /// <summary>
    /// <c>AtkUnitBase.Flags1A3</c> 的 bit6：禁用 <c>WindowCollisionNode</c> 交互。
    /// </summary>
    /// <remarks>
    /// 打开后引擎不再响应"按住窗口拖动"和窗口间的碰撞，窗口位置只由本插件改写。
    /// </remarks>
    private const byte DisableWindowCollisionInteraction = 0x40;

    private readonly Configuration configuration;
    private readonly AddonCloseGuard closeGuard;

    private AtkUnitBase* addonPtr;
    private Vector2 lastKnownPosition;
    private DateTime pendingSaveAtUtc;
    private bool savePending;
    private bool wantVisible;

    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    internal NoticeWindow(Configuration configuration, AddonCloseGuard closeGuard)
    {
        this.configuration = configuration;
        this.closeGuard = closeGuard;

        this.InternalName = AddonInternalName;
        this.Title = string.Empty;
        this.Subtitle = string.Empty;
        this.Size = PanelSize;
        this.OpenInBounds = false;
        this.RememberClosePosition = false;
        this.EnableContextMenu = false;
        this.CreateWindowNode = static () => new WindowNode
        {
            ShowCloseButton = true,
            ShowConfigButton = false,
            ShowHelpButton = false,
        };
    }

    /// <summary>
    /// addon 是否仍由本插件持有且有效。
    /// </summary>
    /// <remarks>
    /// 返回主菜单、跨区这类场景会让引擎重建整个 UI，addon 被销毁后 <see cref="OnFinalize"/> 会把指针清掉。
    /// 这个属性就是判断"能不能继续往这个 addon 上写东西"的入口。
    /// </remarks>
    public bool IsOperational => this.addonPtr is not null;

    /// <summary>
    /// 窗口面板当前是否显示在画面上。
    /// </summary>
    public bool IsPanelVisible => this.addonPtr is not null && this.addonPtr->IsVisible;

    /// <summary>
    /// 窗口面板左上角的屏幕位置（游戏 UI 坐标）。
    /// </summary>
    /// <remarks>
    /// addon 已被销毁时退回配置里记下的最后位置，这样覆盖层不会跳到 (0,0)。
    /// </remarks>
    public Vector2 PanelPosition => this.addonPtr is not null
        ? new Vector2(this.addonPtr->X, this.addonPtr->Y)
        : new Vector2(this.configuration.NativeWindowX, this.configuration.NativeWindowY);

    protected override void OnSetup(AtkUnitBase* addon, Span<AtkValue> atkValueSpan)
    {
        this.addonPtr = addon;

        // 界面隐藏模式（Del）下保持可见。
        addon->IgnoreUIDisplayMode = true;

        // 失焦时不响应 Esc 关闭。
        addon->DisableUnfocusedCloseOnEsc = true;

        // 过场加载时不因 LoadScreen 被关闭。
        addon->DisableCloseOnLoadScreen = true;

        // 拖动交给 DragAreaOverlay，这里关掉引擎自己的窗口拖动与碰撞交互。
        addon->Flags1A3 |= DisableWindowCollisionInteraction;

        if (this.configuration.HasNativeWindowPosition)
            this.SetPanelPosition(new Vector2(this.configuration.NativeWindowX, this.configuration.NativeWindowY));

        this.lastKnownPosition = new Vector2(addon->X, addon->Y);
    }

    protected override void OnShow(AtkUnitBase* addon)
    {
        this.wantVisible = true;
    }

    protected override void OnUpdate(AtkUnitBase* addon)
    {
        addon->IgnoreUIDisplayMode = true;

        // 引擎重建 UI 时会把标志位刷回默认值，每帧补一次这个关闭位。
        addon->Flags1A3 |= DisableWindowCollisionInteraction;

        // 兜底：任何绕过 Close/Hide 虚表把窗口藏起来的路径，都在下一帧恢复显示。
        if (this.wantVisible && !addon->IsVisible)
            addon->IsVisible = true;

        this.TrackPosition(addon);
    }

    protected override void OnFinalize(AtkUnitBase* addon)
    {
        this.FlushPosition();

        // addon 已销毁，指针作废。
        this.addonPtr = null;

        // 真正关闭之后立刻收回放行，避免后续输入直接关掉重开的窗口。
        this.closeGuard.AllowClose = false;
    }

    /// <summary>
    /// 切换窗口显示状态。
    /// </summary>
    public void SetVisible(bool visible)
    {
        this.wantVisible = visible;

        if (!visible)
        {
            this.FlushPosition();

            if (this.addonPtr is null || !this.addonPtr->IsVisible)
                return;

            // 放行隐藏，但随后的 Close 仍被拦住，addon 实例因此得以保留。
            this.closeGuard.AllowHide = true;
            try
            {
                this.addonPtr->Hide(false, false, 0);
            }
            finally
            {
                this.closeGuard.AllowHide = false;
            }

            return;
        }

        if (this.addonPtr is null)
        {
            this.Open();
            return;
        }

        if (!this.addonPtr->IsVisible)
            this.addonPtr->Show(false, 0);
    }

    /// <summary>
    /// 把窗口直接摆到指定的屏幕位置（游戏 UI 坐标），同时记进配置。
    /// </summary>
    public void SetPanelPosition(Vector2 panelPosition)
    {
        if (this.addonPtr is null)
            return;

        this.SetWindowPosition(panelPosition);
        this.lastKnownPosition = panelPosition;
        this.RecordPosition(panelPosition);
    }

    /// <summary>
    /// 把窗口移到当前游戏画面的正中央。
    /// </summary>
    public void MoveToScreenCenter()
    {
        if (this.addonPtr is null)
            return;

        var stage = AtkStage.Instance();
        if (stage is null)
            return;

        var screenSize = (Vector2)stage->ScreenSize;
        var target = (screenSize / 2f) - (PanelSize / 2f);

        this.SetPanelPosition(target);
        this.FlushPosition();
    }

    /// <summary>
    /// 把待写入的位置立刻落盘。
    /// </summary>
    public void FlushPosition()
    {
        if (!this.savePending)
            return;

        this.savePending = false;
        this.configuration.Save();
    }

    public override void Dispose()
    {
        this.FlushPosition();

        this.closeGuard.AllowClose = true;
        base.Dispose();
        this.closeGuard.AllowClose = false;
        this.addonPtr = null;
    }

    /// <summary>
    /// 丢弃一个 addon 已被引擎销毁的实例，不触发任何引擎调用。
    /// </summary>
    /// <remarks>
    /// 这种实例的 <see cref="NativeAddon"/> 内部指针已经悬空，走 <see cref="Dispose"/> 会访问野指针，
    /// 所以只能把它从 KamiToolKit 的静态注册表里摘掉，让后续清理跳过它。
    /// </remarks>
    public void Discard()
    {
        this.FlushPosition();

        NativeAddonRegistry.Unregister(this);
        this.addonPtr = null;
    }

    private void TrackPosition(AtkUnitBase* addon)
    {
        var current = new Vector2(addon->X, addon->Y);
        if (current != this.lastKnownPosition)
        {
            this.lastKnownPosition = current;
            this.RecordPosition(current);
            return;
        }

        if (this.savePending && DateTime.UtcNow >= this.pendingSaveAtUtc)
            this.FlushPosition();
    }

    /// <summary>
    /// 位置先写进内存里的配置对象，落盘则等拖动停下后再做。
    /// </summary>
    private void RecordPosition(Vector2 position)
    {
        this.configuration.NativeWindowX = position.X;
        this.configuration.NativeWindowY = position.Y;
        this.configuration.HasNativeWindowPosition = true;

        this.pendingSaveAtUtc = DateTime.UtcNow.AddMilliseconds(SavePositionDelayMilliseconds);
        this.savePending = true;
    }
}
