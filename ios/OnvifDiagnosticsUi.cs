using Foundation;
using UIKit;
using WebKit;
using V380Cameras.App;

namespace V380Cameras;

internal sealed class OnvifDiagnosticsUi(UIViewController controller, CameraManager manager) : WKScriptMessageHandler
{
    public override void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message)
    {
        var frame = message.FrameInfo;
        var origin = frame.SecurityOrigin;
        if (!frame.MainFrame || origin.Protocol != "http" || origin.Host != "127.0.0.1"
            || origin.Port != new Uri(manager.Url).Port || controller.PresentedViewController != null) return;

        var cameras = manager.Describe().Where(c => !c.Remote).ToArray();
        if (cameras.Length == 0)
        {
            ShowMessage("ONVIF event probe", "Add a local Wi-Fi camera first. The V380 relay cannot carry ONVIF requests.");
            return;
        }
        Start(cameras[0].Id);
    }

    private void Start(string cameraId)
    {
        var camera = manager.FindLocalCamera(cameraId);
        if (camera == null)
        {
            ShowMessage("ONVIF event probe", "The selected camera is not configured as a local Wi-Fi camera.");
            return;
        }

        var report = new UIViewController { Title = "ONVIF event probe" };
        report.View!.BackgroundColor = UIColor.SystemBackground;
        var text = new UITextView
        {
            Editable = false,
            Font = UIFont.MonospacedDigitSystemFontOfSize(13, UIFontWeight.Regular),
            TranslatesAutoresizingMaskIntoConstraints = false,
            BackgroundColor = UIColor.SystemBackground
        };
        report.View.AddSubview(text);
        NSLayoutConstraint.ActivateConstraints([
            text.TopAnchor.ConstraintEqualTo(report.View.SafeAreaLayoutGuide.TopAnchor),
            text.BottomAnchor.ConstraintEqualTo(report.View.SafeAreaLayoutGuide.BottomAnchor),
            text.LeadingAnchor.ConstraintEqualTo(report.View.SafeAreaLayoutGuide.LeadingAnchor, 8),
            text.TrailingAnchor.ConstraintEqualTo(report.View.SafeAreaLayoutGuide.TrailingAnchor, -8)
        ]);

        var sheet = new UINavigationController(report) { ModalInPresentation = true };
        var lines = new Queue<string>(300);
        var stop = new CancellationTokenSource();
        bool closed = false;
        var app = UIApplication.SharedApplication;
        var stopButton = new UIBarButtonItem("Stop", UIBarButtonItemStyle.Plain, (_, _) => stop.Cancel());
        var copy = new UIBarButtonItem("Copy", UIBarButtonItemStyle.Plain, (_, _) => UIPasteboard.General.String = text.Text);
        report.NavigationItem.RightBarButtonItems = [copy, stopButton];
        report.NavigationItem.LeftBarButtonItem = new UIBarButtonItem("Done", UIBarButtonItemStyle.Done, (_, _) =>
        {
            closed = true;
            stop.Cancel();
            sheet.DismissViewController(true, null);
        });
        controller.PresentViewController(sheet, true, null);

        void Log(string line) => app.BeginInvokeOnMainThread(() =>
        {
            if (closed) return;
            if (lines.Count == 300) lines.Dequeue();
            lines.Enqueue($"{DateTimeOffset.Now:HH:mm:ss}  {line}");
            text.Text = string.Join(Environment.NewLine, lines);
            text.ScrollRangeToVisible(new NSRange(Math.Max(0, text.Text.Length - 1), 1));
        });

        _ = RunAsync();
        async Task RunAsync()
        {
            try
            {
                Log($"Local ONVIF probe · {camera.Name} · {camera.Host}");
                Log("Keep the app open and trigger motion during PullMessages.");
                await OnvifProbe.RunAsync(camera.Host, camera.Username, camera.Password, Log, stop.Token);
            }
            catch (OperationCanceledException) { Log("Probe stopped."); }
            catch (Exception ex) { Log($"Probe failed · {ex.GetType().Name} · {ex.Message}"); }
            finally
            {
                Log("Done. Copy the report to share it.");
                app.BeginInvokeOnMainThread(() => { stopButton.Enabled = false; stop.Dispose(); });
            }
        }
    }

    private void ShowMessage(string title, string message)
    {
        var alert = UIAlertController.Create(title, message, UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create("OK", UIAlertActionStyle.Cancel, null));
        controller.PresentViewController(alert, true, null);
    }
}
