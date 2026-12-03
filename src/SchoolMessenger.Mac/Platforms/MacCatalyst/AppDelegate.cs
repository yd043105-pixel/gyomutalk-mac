using Foundation;
using UIKit;
namespace SchoolMessenger.Mobile;
[Register("AppDelegate")]
public sealed class AppDelegate:MauiUIApplicationDelegate
{
    protected override MauiApp CreateMauiApp()=>MauiProgram.CreateMauiApp();
    [Export("canInstallGyomutalkUpdate")]
    public bool CanInstallGyomutalkUpdate()=>MessengerPage.Active is {} page&&page.Navigation.NavigationStack.Count<=1;
    // Esc anywhere in the window goes back from an opened page. While a dialog is up, or letters are being composed, Esc stays theirs.
    UIKeyCommand? escape;
    public override UIKeyCommand[]? KeyCommands
    {
        get
        {
            if(escape is null){escape=UIKeyCommand.Create(UIKeyCommand.Escape,0,new ObjCRuntime.Selector("closeGyomutalkPage:"));escape.WantsPriorityOverSystemBehavior=true;}
            return [..base.KeyCommands??[],escape];
        }
    }
    [Export("closeGyomutalkPage:")]
    public async void ClosePage(UIKeyCommand command){if(MessengerPage.Active is {} page)await page.MacEscape();}
    public override bool CanPerform(ObjCRuntime.Selector action,NSObject? withSender)
    {
        if(action.Name!="closeGyomutalkPage:")return base.CanPerform(action,withSender);
        var window=UIApplication.SharedApplication.ConnectedScenes.OfType<UIWindowScene>().SelectMany(s=>s.Windows).FirstOrDefault(w=>w.IsKeyWindow);
        return MessengerPage.Active is{MacCanEscape:true}&&window?.RootViewController?.PresentedViewController is null&&!Composing(window);
    }
    static bool Composing(UIView? view)=>view is not null&&(view is{IsFirstResponder:true} and IUITextInput{MarkedTextRange:not null}||view.Subviews.Any(Composing));
    public override bool FinishedLaunching(UIApplication application,NSDictionary? options)
    {
        var result=base.FinishedLaunching(application,options);
#if MAC_VERIFY
        MainThread.BeginInvokeOnMainThread(async()=>{MacUpdater.Initialize(false);await MacRuntimeChecks.Run();});
#else
        MainThread.BeginInvokeOnMainThread(()=>MacUpdater.Initialize(true));
#endif
        return result;
    }
}
