using AwAUI.Platform;
using AwAUI.UI;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    static readonly int[] Pages = [Preview.Clock, 3, 4, Preview.Voice, Preview.Settings];
    static int Adjacent(int[] pages, int current, bool forward) =>
        pages[(Array.IndexOf(pages, current) + (forward ? 1 : pages.Length - 1)) % pages.Length];
    int MainView => model.DeviceMetric switch
    {
        Preview.Hourly or Preview.Forecast => Preview.Clock,
        Preview.Assistant or Preview.Listening or Preview.Dictating => Preview.Voice,
        Preview.Menu or Preview.Schedule => Preview.Settings,
        0 or 1 or 2 or 5 => 4,
        var id => id
    };

    readonly Ref<Element> dialSurface = new();
    IDisposable? animation;
    long lastWheel, allowDictationAt;
    bool dragged;
    (int View, long Device, int X, int Y, long When, long Finger, PanelSettings? Draft)? contact;
    int Visible => ShowingNotice ? -1 : model.DeviceMetric;
    void Animate()
    {
        animation?.Dispose();
        animation = null;
        if (!IsMounted || page is not (0 or 3)) return;
        if (dialSurface.Current is not DrawingSurfaceElement surface) return;
        surface.InvalidatePaint();
        if (preview.NeedsFrame)
            animation = HostWindow?.Host?.Root.Clock?.Schedule(TimeSpan.FromMilliseconds(16), Animate);
    }

    void WatchInput(Div dial, long device)
    {
        static (int X, int Y) Point(PointerEvent e)
        {
            var bounds = e.CurrentTarget!.GetBoundingClientRect();
            return ((int)((e.Position.X - bounds.Left - 4) * 480 / (bounds.Width - 8)),
                    (int)((e.Position.Y - bounds.Top - 4) * 480 / (bounds.Height - 8)));
        }
        dial.OnPointerDown = e =>
        {
            if (e.Button != PointerButtons.Left || contact != null) return;
            var (x,y) = Point(e);
            if (!PanelImage.VisiblePixel(x, y, preview.Theme)) return;
            if (Visible == Preview.Dictating && device == (ActivePanel?.Id ?? 0) &&
                PanelImage.Touch(Preview.Dictating, x, y, x, y, 0, preview.Theme) == 8)
            {
                e.StopPropagation();
                allowDictationAt = Environment.TickCount64 + 300;
                Gesture(8, x, y);
                return;
            }
            dragged = false;
            contact = (Visible, device, x, y, Environment.TickCount64, e.PointerId, null);
            e.CurrentTarget!.SetPointerCapture(e.PointerId);
            e.StopPropagation();
        };
        void Sample(PointerEvent e, bool release)
        {
            if (contact is not { } start || e.PointerId != start.Finger) return;
            var (x,y) = Point(e);
            if (start.View == Preview.Menu && Visible == start.View)
            {
                var panel = ActivePanel;
                if (start.Device == (panel?.Id ?? 0) &&
                    preview.DragLevel(panel?.Settings ?? demo, start.X, start.Y, x, y, start.Draft != null) is { } next)
                {
                    if (release)
                    {
                        contact = null;
                        e.CurrentTarget!.ReleasePointerCapture(e.PointerId);
                        Apply(panel, next);
                    }
                    else if (next != start.Draft)
                    {
                        start.Draft = next;
                        contact = start;
                        Invalidate();
                    }
                    return;
                }
            }
            if (start.Draft != null)
            {
                contact = null;
                e.CurrentTarget!.ReleasePointerCapture(e.PointerId);
                Invalidate();
                return;
            }
            if (Math.Abs(start.X-x) > 16 || Math.Abs(start.Y-y) > 16) dragged = true;
            int gesture = PanelImage.Touch(start.View, start.X, start.Y, x, y, (uint)(Environment.TickCount64 - start.When), preview.Theme);
            if (dragged && gesture is 5 or 8) gesture = 0;
            if (gesture == 8 && start.View == Preview.Voice && start.When < allowDictationAt) gesture = 0;
            if (!release && gesture is not (>= 1 and <= 4)) return;
            contact = null;
            e.CurrentTarget!.ReleasePointerCapture(e.PointerId);
            if (start.View == Visible && start.Device == (ActivePanel?.Id ?? 0)) Gesture(gesture, start.X, start.Y);
        }
        dial.OnPointerMove = e => Sample(e, false);
        dial.OnPointerUp = e => Sample(e, true);
        dial.OnPointerCancel = _ => Change(() => contact = null);
        dial.OnWheel = e =>
        {
            if (contact != null) return;
            bool horizontal = Math.Abs(e.DeltaX) > Math.Abs(e.DeltaY);
            if (!horizontal && e.DeltaY == 0) return;
            e.PreventDefault();
            long now = Environment.TickCount64;
            if (now - lastWheel < 260) return;
            lastWheel = now;
            Gesture(horizontal ? (e.DeltaX > 0 ? 1 : 2) : (e.DeltaY > 0 ? 3 : 4));
        };
    }

    void Gesture(int gesture, int x = 240, int y = 240)
    {
        if (gesture == 0) return;
        if (ShowingNotice)
        {
            if (gesture is 1 or 2 or 5) Change(() => dismissedNotice = sessions.LastNotice!.Until);
            return;
        }
        var panel = ActivePanel;
        var values = panel?.Settings ?? demo;
        int view = model.DeviceMetric;
        bool horizontal = gesture is 1 or 2;
        if (horizontal && (view is Preview.Assistant or Preview.Listening or Preview.Dictating ||
            (MainView == Preview.Settings && view != Preview.Settings && gesture == 1))) return;
        if (MainView == 4 && (view != 4 || !horizontal))
        {
            int next = PanelImage.HardwareView(view, gesture, y, preview.Theme);
            if (next == view) return;
            model.DeviceMetric = next;
            if (!horizontal) gesture = next == 4 ? 4 : 3;
        }
        else if (MainView == 3 && (!horizontal || preview.Card != 0))
        {
            var old = preview.Card;
            preview.NavigateSession(sessions.Screen, gesture, x, y);
            if (preview.Card == old) return;
            if (gesture == 8) gesture = old == 0 ? 3 : preview.Card == 0 ? 4 : x < 240 ? 2 : 1;
        }
        else if (MainView == Preview.Clock && view != Preview.Clock)
        {
            int nextView = view;
            int slideDir = gesture;
            if (view == Preview.Hourly)
            {
                if (gesture is 1 or 8) { nextView = Preview.Forecast; slideDir = 1; }
                else if (gesture == 2) { nextView = Preview.Clock; slideDir = 2; }
                else if (gesture == 4) { nextView = Preview.Clock; slideDir = 4; }
            }
            else if (view == Preview.Forecast)
            {
                if (gesture == 2) { nextView = Preview.Hourly; slideDir = 2; }
                else if (gesture is 4 or 8) { nextView = Preview.Clock; slideDir = 4; }
            }
            if (nextView == view) return;
            model.DeviceMetric = nextView;
            gesture = slideDir;
        }
        else if (MainView == Preview.Settings && view != Preview.Settings && gesture == 2)
        {
            // Right-swipe back on any Settings subpage with a back arrow
            model.DeviceMetric = preview.Control(view, values, voice.DisplayCount > 0,
                panel?.ClockReady ?? true, gesture: 2).View;
        }
        else if (horizontal)
        {
            model.DeviceMetric = Adjacent(Pages, MainView, gesture == 1);
            preview.Card = 0;
            preview.ResetMenu();
        }
        else if (MainView == Preview.Voice)
        {
            if (view == Preview.Voice && gesture == 3) model.DeviceMetric = Preview.Assistant;
            else if (gesture == 8 && view is Preview.Assistant or Preview.Voice or Preview.Dictating)
            {
                model.DeviceMetric = view switch
                {
                    Preview.Assistant => Preview.Listening,
                    Preview.Dictating => Preview.Voice,
                    _ => Preview.Dictating
                };
                preview.StopSlide();
                Invalidate();
                return;
            }
            else if (view is Preview.Assistant or Preview.Listening && gesture == 4) model.DeviceMetric = Preview.Voice;
            else return;
        }
        else if (MainView == Preview.Clock && gesture is 3 or 8)
        {
            model.DeviceMetric = Preview.Hourly;
            gesture = 3;
        }
        else if (MainView == Preview.Settings && (view == Preview.Settings ? gesture == 3 : gesture == 4))
        {
            // Nested screens can share a view ID. Let the device menu resolve the parent.
            model.DeviceMetric = preview.Control(view, values, voice.DisplayCount > 0,
                panel?.ClockReady ?? true, gesture: gesture).View;
        }
        else if (gesture == 8 && MainView == Preview.Settings)
        {
            var result = preview.Control(view, values, voice.DisplayCount > 0, panel?.ClockReady ?? true, x, y);
            model.DeviceMetric = result.View;
            if (result.Action == 1) Apply(panel, result.Values);
            if (result.Action is >= 3 and <= 6)
            {
                deviceTab = 1;
                ApplyTheme(panel, result.Action - 3);
            }
            if (result.Action == 2) { deviceTab = 2; Go(3); }
            Invalidate();
            return;
        }
        else return;
        preview.Slide(gesture);
        Invalidate();
        Animate();
    }
}
