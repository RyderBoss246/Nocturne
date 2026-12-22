using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace GlassPlayer;

// The queue panel: play, remove, clear (with undo), drag to reorder. Also what both lists share: right-click menus and
// arrow keys that move without playing.
public partial class MainWindow
{
    object? pressed;        // the song under a mouse press: it plays when you let go, unless the press turns into a drag
    Point pressedAt;
    QueueItem? dragged;     // the song being dragged
    Point dragAt;           // where the mouse is, in the queue list's coordinates
    int dragTo = -1;        // where it would land (-1 = where it already is)
    double dragOffset;      // how far the queue was scrolled when that was worked out
    readonly DispatcherTimer dragScroll = new() { Interval = TimeSpan.FromMilliseconds(16) };
    ScrollViewer? queueScroll;

    void InitQueue()
    {
        dragScroll.Tick += (_, _) => DragAutoScroll();
        List.ContextMenu = new ContextMenu { Style = (Style)FindResource("Menu") };
        List.ContextMenuOpening += (_, e) => e.Handled = !FillMenu(List, RowUnder(List, e.OriginalSource)?.DataContext);
        QueueList.ContextMenu = new ContextMenu { Style = (Style)FindResource("Menu") };
        QueueList.ContextMenuOpening += (_, e) => e.Handled = dragged != null || !FillMenu(QueueList, RowUnder(QueueList, e.OriginalSource)?.DataContext);
        foreach (var list in new[] { List, QueueList })
        {
            // A list plays a row the moment it is pressed, and every row the mouse then passes over. Here a row plays when
            // you let go of it, so a press can also become a drag, and a slip onto the next row doesn't start two songs.
            list.PreviewMouseLeftButtonDown += Row_Press;
            list.PreviewMouseMove += Row_Move;
            list.PreviewMouseLeftButtonUp += Row_Release;
            // it would also play a row you right-click; that only opens the menu
            list.PreviewMouseRightButtonDown += (_, e) => { if (RowUnder(list, e.OriginalSource) is { } row) { row.Focus(); e.Handled = true; } };
            list.PreviewKeyDown += List_PreviewKeyDown;
        }
        pb.Changed += UpdateQueueEmpty;
        UpdateQueueEmpty();
    }

    void UpdateQueueEmpty()
    {
        bool shown = QueueTab.IsChecked == true;
        QueueEmpty.Visibility = pb.Queue.Count == 0 && shown ? Visibility.Visible : Visibility.Collapsed;
        ClearQueueBtn.IsEnabled = pb.Queue.Count > pb.Index + 1;
    }

    // ---- play, remove, clear ----
    void PlayQueueItem(QueueItem q)
    {
        int i = pb.Queue.IndexOf(q);
        if (i >= 0 && i != pb.Index) _ = pb.PlayAt(i);
    }

    // screen readers (and Windows' accessibility tools) select a row to play it; the mouse goes through Row_Release
    void QueueList_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (QueueList.SelectedItem is not QueueItem q) return;
        QueueList.SelectedItem = null;
        PlayQueueItem(q);
    }

    void RemoveQueue_Click(object s, RoutedEventArgs e)
    {
        if (s is FrameworkElement { DataContext: QueueItem q }) pb.Remove(q);
    }

    void ClearQueue_Click(object s, RoutedEventArgs e)
    {
        var (count, undo) = pb.ClearUpcoming();
        if (count > 0) ShowNotice($"Cleared {count} upcoming song{(count == 1 ? "" : "s")}.", "Undo", undo);
    }

    /// <summary>Puts the current song at the top of the queue panel, so what comes next is in view. Leaves it alone while you use it.</summary>
    void ShowCurrentInQueue()
    {
        if (QueueList.IsMouseOver || dragged != null) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (pb.Current is not { } it || !QueueList.IsVisible) return;
            queueScroll ??= FindScroll(QueueList);
            if (queueScroll == null) return;
            FrameworkElement? Row() => QueueList.ItemContainerGenerator.ContainerFromItem(it) as FrameworkElement;
            if (Row() == null) { QueueList.ScrollIntoView(it); QueueList.UpdateLayout(); }
            if (Row() is { } row) SmoothScroll(queueScroll, queueScroll.VerticalOffset + row.TranslatePoint(new Point(), queueScroll).Y);
        }, DispatcherPriority.Loaded);
    }

    // ---- drag to reorder ----
    static T? Above<T>(object? from, DependencyObject stop) where T : DependencyObject
    {
        for (var d = from as DependencyObject; d != null && d != stop; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T hit) return hit;
        return null;
    }

    static ListBoxItem? RowUnder(ListBox list, object? source) => Above<ListBoxItem>(source, list);

    void Row_Press(object s, MouseButtonEventArgs e)
    {
        pressed = null;
        var list = (ListBox)s;
        if (Above<ButtonBase>(e.OriginalSource, list) != null) return; // the + and x buttons do their own thing
        if (RowUnder(list, e.OriginalSource) is not { } row) return;
        pressed = row.DataContext;
        pressedAt = e.GetPosition(list);
        row.Focus();
        e.Handled = true;
    }

    static bool Moved(Point a, Point b) => Math.Abs(a.Y - b.Y) >= SystemParameters.MinimumVerticalDragDistance || Math.Abs(a.X - b.X) >= SystemParameters.MinimumHorizontalDragDistance;

    void Row_Move(object s, MouseEventArgs e)
    {
        if (pressed == null) return;
        if (e.LeftButton != MouseButtonState.Pressed && !TestMode.MouseHeld) { pressed = null; return; } // let go somewhere else
        var at = e.GetPosition((ListBox)s);
        if (!Moved(at, pressedAt)) return;
        if (e.StylusDevice != null) { pressed = null; return; } // a finger dragging the list is scrolling it
        // in the queue, a press that moves picks the song up (played songs and the current one stay put)
        if (s == QueueList && pressed is QueueItem q && pb.Queue.IndexOf(q) > pb.Index) { pressed = null; StartQueueDrag(q, at); }
    }

    void Row_Release(object s, MouseButtonEventArgs e)
    {
        if (pressed is not { } it) return;
        pressed = null;
        e.Handled = true;
        var list = (ListBox)s;
        // still on the same row (or in the same spot, if the list scrolled a half-hidden row into view meanwhile)
        if (RowUnder(list, e.OriginalSource)?.DataContext != it && Moved(e.GetPosition(list), pressedAt)) return;
        if (it is QueueItem q) PlayQueueItem(q); else ActivateRow(it);
    }

    void StartQueueDrag(QueueItem q, Point at)
    {
        dragged = q;
        QueueDragLayer.Visibility = Visibility.Visible;
        if (!Mouse.Capture(QueueDragLayer)) { EndQueueDrag(false); return; } // keeps the drag alive outside the panel, even outside the window
        q.IsDragged = true;
        GhostCover.Url = q.Thumb;
        GhostTitle.Text = q.Title;
        QueueGhost.Visibility = Visibility.Visible;
        dragScroll.Start();
        UpdateQueueDrag(at);
    }

    void QueueDrag_Move(object s, MouseEventArgs e) { if (dragged != null) UpdateQueueDrag(e.GetPosition(QueueList)); }
    void QueueDrag_Drop(object s, MouseButtonEventArgs e) { if (dragged == null) return; e.Handled = true; UpdateQueueDrag(e.GetPosition(QueueList)); EndQueueDrag(true); }
    void QueueDrag_Lost(object s, MouseEventArgs e) => EndQueueDrag(false); // Alt+Tab and the like: nothing moves

    /// <summary>The queue rows on screen, top to bottom: index, the row's edges, and where the song itself starts (below its section title).</summary>
    List<(int I, double Top, double Song, double Bottom)> QueueRows()
    {
        var rows = new List<(int, double, double, double)>();
        if (FindChild<VirtualizingStackPanel>(QueueList) is not { } panel) return rows;
        foreach (UIElement child in panel.Children)
        {
            int i = QueueList.ItemContainerGenerator.IndexFromContainer(child);
            if (i < 0 || child is not ListBoxItem { IsVisible: true } row) continue;
            double top = row.TranslatePoint(new Point(), QueueList).Y;
            var song = FindChild<Grid>(row, "song");
            rows.Add((i, top, song?.TranslatePoint(new Point(), QueueList).Y ?? top, top + row.ActualHeight));
        }
        rows.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return rows;
    }

    static T? FindChild<T>(DependencyObject d, string? name = null) where T : FrameworkElement
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is T hit && (name == null || hit.Name == name)) return hit;
            if (FindChild<T>(c, name) is { } r) return r;
        }
        return null;
    }

    /// <summary>Works out where the song would land for this mouse position, and shows it: a line at the spot and the song's name by the cursor.</summary>
    void UpdateQueueDrag(Point at)
    {
        if (dragged is not { } q) return;
        dragAt = at;
        dragOffset = queueScroll?.VerticalOffset ?? 0;
        int from = pb.Queue.IndexOf(q);
        if (from <= pb.Index) { EndQueueDrag(false); return; } // it started playing (or was removed) meanwhile
        Canvas.SetLeft(QueueGhost, Math.Clamp(at.X + 14, 0, Math.Max(0, QueueList.ActualWidth - 60)));
        Canvas.SetTop(QueueGhost, at.Y - 18);

        var rows = QueueRows().Where(r => r.I > pb.Index).ToList();
        dragTo = -1;
        QueueDropLine.Visibility = Visibility.Collapsed;
        if (rows.Count == 0) return;
        // the gap it falls into: before the first song whose middle is below the mouse, or after the last one on screen
        int k = rows.FindIndex(r => at.Y < (r.Song + r.Bottom) / 2);
        int gap = k >= 0 ? rows[k].I : rows[^1].I + 1;
        int to = gap > from ? gap - 1 : gap; // its place once it is lifted out
        if (to == from) return;              // back where it was: no line, nothing to do
        dragTo = to;
        double y = k < 0 ? rows[^1].Bottom : rows[k].Top;
        // at a section title: under it when the song joins that section, above it when it joins the one before
        if (k >= 0 && pb.Queue[gap] is { Header: not null } next && next.Origin == pb.LandingPart(q, to)) y = rows[k].Song - 4;
        QueueDropLine.Width = Math.Max(0, QueueList.ActualWidth - 8);
        Canvas.SetLeft(QueueDropLine, 4);
        Canvas.SetTop(QueueDropLine, Math.Clamp(y - 1, 0, Math.Max(0, QueueList.ActualHeight - 2)));
        QueueDropLine.Visibility = Visibility.Visible;
    }

    /// <summary>Near the top or bottom edge the queue scrolls by itself, faster the closer you get. The mouse wheel works too.</summary>
    void DragAutoScroll()
    {
        if (dragged == null) { dragScroll.Stop(); return; }
        queueScroll ??= FindScroll(QueueList);
        if (queueScroll == null) return;
        const double edge = 44;
        double h = QueueList.ActualHeight;
        double pull = dragAt.Y < edge ? -(edge - dragAt.Y) : dragAt.Y > h - edge ? dragAt.Y - (h - edge) : 0;
        if (pull != 0)
        {
            scrollTargets.Remove(queueScroll); // the wheel's glide would fight it
            queueScroll.ScrollToVerticalOffset(queueScroll.VerticalOffset + Math.Clamp(pull / edge, -1.5, 1.5) * 9);
            QueueList.UpdateLayout();
        }
        if (queueScroll.VerticalOffset != dragOffset) UpdateQueueDrag(dragAt); // other rows are under the mouse now
    }

    void EndQueueDrag(bool drop)
    {
        if (dragged is not { } q) return;
        int to = dragTo;
        dragged = null; // first, so letting go of the mouse below doesn't come back in here
        dragTo = -1;
        dragScroll.Stop();
        q.IsDragged = false;
        QueueGhost.Visibility = QueueDropLine.Visibility = Visibility.Collapsed;
        if (Mouse.Captured == QueueDragLayer) Mouse.Capture(null);
        QueueDragLayer.Visibility = Visibility.Collapsed;
        if (drop && to >= 0) pb.Move(q, to);
    }

    // ---- right-click menus (also the menu key): everything dragging does, without dragging ----
    /// <summary>Fills the list's menu for this row. False (no menu) when there is nothing to offer.</summary>
    bool FillMenu(ListBox list, object? row)
    {
        var menu = list.ContextMenu!;
        menu.Items.Clear();
        foreach (var key in new[] { "AcHover", "GlassEdge" }) menu.Resources[key] = Resources[key]; // a menu is its own little window: give it the accent colour
        var style = (Style)FindResource("MenuRow");
        void Add(string glyph, string text, Action act, bool enabled = true)
        {
            var item = new MenuItem { Header = text, Tag = glyph, Style = style, IsEnabled = enabled };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        switch (row)
        {
            case Track t:
                Add("\uE768", "Play", () => ActivateRow(t));
                Add("\uE893", "Play next", () => { pb.PlayNext(t); Status.Text = $"Playing next: {t.Title}"; });
                Add("\uE710", "Add to queue", () => { pb.Enqueue(t); Status.Text = $"Added to queue: {t.Title}"; });
                if (t.Source != "Local") Add("\uE93E", "Play songs like this", () => _ = pb.StartRadio(t));
                if (SongLink(t) is { } link) Add("\uE71B", "Copy song link", () => _ = CopyLinkAsync(link));
                return true;
            case PlaylistRef p:
                Add("\uE8E5", "Open", () => _ = OpenPlaylistAsync(p));
                return true;
            case QueueItem q:
            {
                int i = pb.Queue.IndexOf(q), first = pb.Index + 1, last = pb.Queue.Count - 1;
                if (i < 0) return false;
                if (i > pb.Index)
                {
                    Add("\uE768", "Play now", () => PlayQueueItem(q));
                    Add("\uE898", "Move to the top", () => pb.Move(q, pb.Index + 1), i > first);
                    Add("\uE70E", "Move up", () => pb.Move(q, pb.Queue.IndexOf(q) - 1), i > first);
                    Add("\uE70D", "Move down", () => pb.Move(q, pb.Queue.IndexOf(q) + 1), i < last);
                    Add("\uE711", "Remove", () => pb.Remove(q));
                }
                else if (i < pb.Index)
                {
                    Add("\uE768", "Play again", () => PlayQueueItem(q));
                    Add("\uE710", "Add to queue", () => pb.Enqueue(q.T));
                    Add("\uE711", "Remove", () => pb.Remove(q));
                }
                if (q.Source != "Local") Add("\uE93E", "Play songs like this", () => _ = pb.StartRadio(q.T));
                if (SongLink(q.T) is { } url) Add("\uE71B", "Copy song link", () => _ = CopyLinkAsync(url));
                return menu.Items.Count > 0;
            }
            default: return false;
        }
    }

    // ---- keyboard: arrows move through a list, Enter plays (a list would otherwise start every song you pass) ----
    void List_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (s is not ListBox list || e.OriginalSource is not ListBoxItem row) return;
        int i = list.ItemContainerGenerator.IndexFromContainer(row);
        if (i < 0) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = e.KeyboardDevice.Modifiers;
        if (HandleListKey(list, i, key, mods)) e.Handled = true;
    }

    /// <summary>Handles a key for the row at <paramref name="i"/>; returns true if it did something.</summary>
    bool HandleListKey(ListBox list, int i, Key key, ModifierKeys mods)
    {
        var q = list == QueueList ? pb.Queue[i] : null;
        if (mods == ModifierKeys.Alt && q != null && key is (Key.Up or Key.Down))
        {
            if (i <= pb.Index) return true;
            if (pb.Move(q, i + (key == Key.Up ? -1 : 1)) is { } moved) FocusRow(list, pb.Queue.IndexOf(moved));
            return true;
        }
        // with Shift or Alt held, arrows still only move (the list itself would play the next song)
        if (mods != ModifierKeys.None && key is Key.Enter or Key.Delete) return false;
        int page = Math.Max(1, (int)(list.ActualHeight / 60) - 1);
        switch (key)
        {
            case Key.Up: FocusRow(list, i - 1); return true;
            case Key.Down: FocusRow(list, i + 1); return true;
            case Key.PageUp: FocusRow(list, Math.Max(0, i - page)); return true;
            case Key.PageDown: FocusRow(list, Math.Min(list.Items.Count - 1, i + page)); return true;
            case Key.Home: FocusRow(list, 0); return true;
            case Key.End: FocusRow(list, list.Items.Count - 1); return true;
            case Key.Enter: if (q != null) PlayQueueItem(q); else ActivateRow(list.Items[i]); return true;
            case Key.Delete when q != null:
                pb.Remove(q);
                FocusRow(list, Math.Min(i, list.Items.Count - 1));
                return true;
        }
        return false;
    }

    static void FocusRow(ListBox list, int i)
    {
        if (i < 0 || i >= list.Items.Count) return;
        list.ScrollIntoView(list.Items[i]);
        list.UpdateLayout();
        (list.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem)?.Focus();
    }

    // ---- queue / lyrics tabs ----
    void SideTab_Checked(object s, RoutedEventArgs e)
    {
        if (!ready) return;
        bool lyrics = LyricsTab.IsChecked == true;
        QueueList.Visibility = lyrics ? Visibility.Collapsed : Visibility.Visible;
        QueueTools.Visibility = lyrics ? Visibility.Collapsed : Visibility.Visible;
        SideLyrics.Visibility = lyrics ? Visibility.Visible : Visibility.Collapsed;
        LyricsTools.Visibility = lyrics ? Visibility.Visible : Visibility.Collapsed;
        UpdateQueueEmpty();
        if (!lyrics) ShowCurrentInQueue();
    }
}
