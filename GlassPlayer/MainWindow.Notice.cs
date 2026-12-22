using System;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Threading;

namespace GlassPlayer;

// Short messages at the bottom of the window: what just happened, sometimes with a button (Undo, Try again).
public partial class MainWindow
{
    readonly DispatcherTimer noticeTimer = new();
    Action? noticeAct;
    bool noticeOpen;

    void InitNotice()
    {
        noticeTimer.Tick += (_, _) =>
        {
            if (Notice.IsMouseOver || Notice.IsKeyboardFocusWithin) return; // stays while you're reaching for it
            HideNotice();
        };
    }

    /// <param name="stay">Until it is closed, or something else has to be said.</param>
    /// <param name="button">A button that does <paramref name="act"/> and closes the message.</param>
    void ShowNotice(string text, string? button = null, Action? act = null, bool stay = false)
    {
        noticeAct = act;
        NoticeText.Text = text;
        NoticeBtn.Content = button;
        NoticeBtn.Visibility = act != null ? Visibility.Visible : Visibility.Collapsed;
        if (!noticeOpen)
        {
            noticeOpen = true;
            Notice.Visibility = Visibility.Visible;
            Anim(Notice, OpacityProperty, 1, 180);
            Anim(NoticeT, TranslateTransform.YProperty, 0, 220);
        }
        noticeTimer.Stop();
        noticeTimer.Interval = TimeSpan.FromSeconds(act != null ? 10 : 7); // longer when there is something to press
        if (!stay) noticeTimer.Start();
        // screen readers read it out without moving the focus
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(NoticeText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    void HideNotice()
    {
        noticeTimer.Stop();
        noticeAct = null;
        if (!noticeOpen) return;
        noticeOpen = false;
        Anim(Notice, OpacityProperty, 0, 160, () => { if (!noticeOpen) Notice.Visibility = Visibility.Collapsed; });
        Anim(NoticeT, TranslateTransform.YProperty, 10, 160);
    }

    void NoticeBtn_Click(object s, RoutedEventArgs e) { var act = noticeAct; HideNotice(); act?.Invoke(); }
    void NoticeClose_Click(object s, RoutedEventArgs e) => HideNotice();
}
