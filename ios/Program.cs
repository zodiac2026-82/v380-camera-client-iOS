using Foundation;
using UIKit;
using WebKit;
using V380Cameras.App;

namespace V380Cameras;

[Register("AppDelegate")]
public sealed class AppDelegate : UIApplicationDelegate
{
    public static void Main(string[] args) => UIApplication.Main(args, null, typeof(AppDelegate));

    public override UIWindow? Window { get; set; }
    private CameraManager manager = null!;
    private Dialogs dialogs = null!;

    public override bool FinishedLaunching(UIApplication app, NSDictionary? options)
    {
        var store = new CameraStore(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        manager = new CameraManager(store, Path.GetTempPath());
        manager.Start();

        var controller = new UIViewController();
        var root = controller.View!;
        root.BackgroundColor = UIColor.Black;
        var config = new WKWebViewConfiguration
        {
            AllowsInlineMediaPlayback = true,
            MediaTypesRequiringUserActionForPlayback = WKAudiovisualMediaTypes.None
        };
        dialogs = new Dialogs(controller);
        config.UserContentController.AddScriptMessageHandler(new CloudDiagnosticsUi(controller, manager), "v380CloudDiagnostics");
        config.UserContentController.AddScriptMessageHandler(new OnvifDiagnosticsUi(controller, manager), "v380OnvifDiagnostics");
        var web = new WKWebView(root.Bounds, config)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            AllowsBackForwardNavigationGestures = true,
            UIDelegate = dialogs
        };
        root.AddSubview(web);
        var safe = root.SafeAreaLayoutGuide;
        NSLayoutConstraint.ActivateConstraints([
            web.TopAnchor.ConstraintEqualTo(safe.TopAnchor),
            web.BottomAnchor.ConstraintEqualTo(safe.BottomAnchor),
            web.LeadingAnchor.ConstraintEqualTo(safe.LeadingAnchor),
            web.TrailingAnchor.ConstraintEqualTo(safe.TrailingAnchor)
        ]);
        Window = new UIWindow(UIScreen.MainScreen.Bounds) { RootViewController = controller };
        Window.MakeKeyAndVisible();
        web.LoadRequest(new NSUrlRequest(new NSUrl(manager.Url)));
        return true;
    }

    public override void DidEnterBackground(UIApplication application) => manager.SetActive(false);
    public override void WillEnterForeground(UIApplication application) => manager.SetActive(true);
}

sealed class Dialogs(UIViewController controller) : WKUIDelegate
{
    public override void RunJavaScriptConfirmPanel(WKWebView webView, string message,
        WKFrameInfo frame, Action<bool> completionHandler)
    {
        var alert = UIAlertController.Create(null, message, UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create("Cancel", UIAlertActionStyle.Cancel, _ => completionHandler(false)));
        alert.AddAction(UIAlertAction.Create("Remove", UIAlertActionStyle.Destructive, _ => completionHandler(true)));
        controller.PresentViewController(alert, true, null);
    }
}
