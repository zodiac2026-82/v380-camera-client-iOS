using System.Globalization;
using Foundation;
using UIKit;
using WebKit;
using V380Cameras.App;

namespace V380Cameras;

internal sealed class CloudDiagnosticsUi(UIViewController controller, CameraManager manager) : WKScriptMessageHandler
{
    public override void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message)
    {
        var frame = message.FrameInfo;
        var origin = frame.SecurityOrigin;
        if (!frame.MainFrame || origin.Protocol != "http" || origin.Host != "127.0.0.1"
            || origin.Port != new Uri(manager.Url).Port || controller.PresentedViewController != null) return;

        var form = UIAlertController.Create("V380 cloud diagnostics",
            "Live tests listen until stopped or disconnected. Keep this screen open to receive MQTT messages. Using the issued ID may disconnect the official app’s live message session.",
            UIAlertControllerStyle.Alert);
        form.AddTextField(field =>
        {
            field.Placeholder = "Account email or username";
            field.KeyboardType = UIKeyboardType.EmailAddress;
            field.AutocapitalizationType = UITextAutocapitalizationType.None;
            field.AutocorrectionType = UITextAutocorrectionType.No;
        });
        form.AddTextField(field =>
        {
            field.Placeholder = "V380 account password";
            field.SecureTextEntry = true;
        });
        var ids = manager.Describe().Select(c => c.DeviceId).Distinct().ToArray();
        form.AddTextField(field =>
        {
            field.Placeholder = "Camera device ID";
            field.KeyboardType = UIKeyboardType.NumberPad;
            if (ids.Length == 1) field.Text = ids[0].ToString(CultureInfo.InvariantCulture);
        });
        form.AddAction(UIAlertAction.Create("Account and live alarms", UIAlertActionStyle.Default, _ => Start(CloudDiagnosticsMode.LiveWithSeparateId)));
        form.AddAction(UIAlertAction.Create("Live test with issued ID", UIAlertActionStyle.Default,
            _ => Start(CloudDiagnosticsMode.LiveWithIssuedId)));
        form.AddAction(UIAlertAction.Create("Account and history only", UIAlertActionStyle.Default, _ => Start(CloudDiagnosticsMode.History)));
        form.AddAction(UIAlertAction.Create("Cancel", UIAlertActionStyle.Cancel, _ => form.TextFields![1].Text = ""));
        controller.PresentViewController(form, true, null);

        async void Start(CloudDiagnosticsMode mode)
        {
            var fields = form.TextFields!;
            string user = (fields[0].Text ?? "").Trim();
            string password = fields[1].Text ?? "";
            fields[1].Text = "";
            var device = fields[2].Text;
            // UIAlertAction handlers can run while the login alert is dismissing.
            for (int i = 0; i < 20 && controller.PresentedViewController == form; i++)
                await Task.Delay(50);
            if (controller.PresentedViewController != null) return;
            if (user.Length is 0 or > 256 || password.Length is 0 or > 256 ||
                !int.TryParse(device, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0)
            {
                var alert = UIAlertController.Create("Check the login details",
                    "Enter your account username, password and numeric camera device ID.", UIAlertControllerStyle.Alert);
                alert.AddAction(UIAlertAction.Create("OK", UIAlertActionStyle.Cancel, null));
                controller.PresentViewController(alert, true, null);
                return;
            }
            ShowReport(user, password, id, mode);
        }
    }

    private void ShowReport(string user, string password, int deviceId, CloudDiagnosticsMode mode)
    {
        var report = new UIViewController { Title = "V380 cloud diagnostics" };
        var view = report.View!;
        view.BackgroundColor = UIColor.SystemBackground;
        var text = new UITextView
        {
            Editable = false,
            Font = UIFont.MonospacedDigitSystemFontOfSize(13, UIFontWeight.Regular),
            TranslatesAutoresizingMaskIntoConstraints = false,
            BackgroundColor = UIColor.SystemBackground
        };
        view.AddSubview(text);
        NSLayoutConstraint.ActivateConstraints([
            text.TopAnchor.ConstraintEqualTo(view.SafeAreaLayoutGuide.TopAnchor),
            text.BottomAnchor.ConstraintEqualTo(view.SafeAreaLayoutGuide.BottomAnchor),
            text.LeadingAnchor.ConstraintEqualTo(view.SafeAreaLayoutGuide.LeadingAnchor, 8),
            text.TrailingAnchor.ConstraintEqualTo(view.SafeAreaLayoutGuide.TrailingAnchor, -8)
        ]);
        var sheet = new UINavigationController(report) { ModalInPresentation = true };
        const int maxLines = 1000;
        var output = new Queue<string>(maxLines);
        int omittedLines = 0;
        bool live = mode != CloudDiagnosticsMode.History;
        bool closed = false;
        var stop = new CancellationTokenSource();
        var app = UIApplication.SharedApplication;
        bool previousIdleTimer = app.IdleTimerDisabled;
        if (live) app.IdleTimerDisabled = true;
        var notifications = NSNotificationCenter.DefaultCenter;
        var background = live ? notifications.AddObserver(UIApplication.DidEnterBackgroundNotification,
            _ => Log("App moved to background · iOS may suspend MQTT")) : null;
        var foreground = live ? notifications.AddObserver(UIApplication.WillEnterForegroundNotification,
            _ => Log("App returned to foreground")) : null;
        var stopButton = new UIBarButtonItem("Stop", UIBarButtonItemStyle.Plain, (_, _) => stop.Cancel());
        var copy = new UIBarButtonItem("Copy", UIBarButtonItemStyle.Plain, (_, _) =>
        {
            UIPasteboard.General.String = text.Text;
        });
        report.NavigationItem.RightBarButtonItems = [copy, stopButton];
        report.NavigationItem.LeftBarButtonItem = new UIBarButtonItem("Done", UIBarButtonItemStyle.Done, (_, _) =>
        {
            closed = true;
            if (stopButton.Enabled) stop.Cancel();
            sheet.DismissViewController(true, null);
        });
        controller.PresentViewController(sheet, true, null);

        void Log(string line)
        {
            var timestamp = DateTimeOffset.Now;
            app.BeginInvokeOnMainThread(() =>
            {
                if (closed) return;
                if (output.Count == maxLines)
                {
                    output.Dequeue();
                    omittedLines++;
                }
                output.Enqueue($"{timestamp:yyyy-MM-dd HH:mm:ss zzz}  {line}");
                text.Text = (omittedLines > 0 ? $"Earlier log lines omitted · {omittedLines}\n" : "") + string.Join("\n", output);
                text.ScrollRangeToVisible(new NSRange(text.Text.Length - 1, 1));
            });
        }

        var cameras = manager.Describe().Where(camera => camera.DeviceId == deviceId).ToArray();
        Log(mode == CloudDiagnosticsMode.History ? "Cloud account, camera and history test"
            : "Cloud account, camera and live event test");
        Log(cameras.Length == 0 ? "Selected camera is not configured in this app."
            : $"Selected camera: {cameras.Length} configured connection(s).");
        foreach (var camera in cameras)
            Log($"  {(camera.Remote ? "V380 relay" : "LAN")} · live picture {(camera.Online ? "recent" : "unavailable")}");
        _ = RunAsync();

        async Task RunAsync()
        {
            try
            {
                using var cameraTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                cameraTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    var list = await manager.ReadDiagnosticRecordingsAsync(deviceId, cameraTimeout.Token);
                    if (list != null)
                    {
                        Log($"Camera SD index · {list.Recordings.Count} recordings today"
                            + (list.Complete ? "" : " · partial"));
                        foreach (var group in list.Recordings.GroupBy(clip => clip.EventType).OrderBy(group => group.Key))
                            Log($"  SD type {group.Key} · {group.Count()} clips · newest {group.Max(clip => clip.StartLocal)} (camera time)");
                    }
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    Log($"Camera SD index unavailable · {ex.GetType().Name}");
                }
                stop.Token.ThrowIfCancellationRequested();
                await CloudDiagnostics.CheckAsync(user, password, deviceId, mode, Log, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { Log("Diagnostics stopped."); }
            catch (Exception ex) { Log($"Diagnostics stopped · {ex.GetType().Name}"); }
            finally
            {
                Log("Done. Copy the report to share it.");
                app.BeginInvokeOnMainThread(() =>
                {
                    stopButton.Enabled = false;
                    if (live) app.IdleTimerDisabled = previousIdleTimer;
                    if (background != null) notifications.RemoveObserver(background);
                    if (foreground != null) notifications.RemoveObserver(foreground);
                    background?.Dispose();
                    foreground?.Dispose();
                    stop.Dispose();
                });
            }
        }
    }
}
