using System.Net.Http;
using System.Runtime.InteropServices;
using Foundation;
namespace SchoolMessenger.Mobile;
internal static class MacUpdater
{
    static IntPtr plugin;
    internal static bool Available=>plugin!=IntPtr.Zero;
    internal static bool CanInstall=>Available&&SendBool(plugin,sel_registerName("canInstallNow"));
    internal static void Initialize(bool automatic)
    {
        try
        {
            var path=Path.Combine(NSBundle.MainBundle.BundlePath,"Contents","PlugIns","GyomutalkUpdater.bundle");
            using var bundle=NSBundle.FromPath(path);
            if(bundle is null||!bundle.Load())return;
            var type=objc_getClass("GYUpdaterPlugin");if(type==IntPtr.Zero)return;
            plugin=Send(Send(type,sel_registerName("alloc")),sel_registerName("init"));
            if(automatic&&Available)Send(plugin,sel_registerName("startUpdater"));
        }
        catch(Exception e){System.Diagnostics.Debug.WriteLine("Updater unavailable: "+e.GetType().Name);}
    }
    internal static async Task Settings(Page page)
    {
        if(!Available){await page.DisplayAlertAsync("프로그램 업데이트","업데이트 구성 요소가 없습니다. 공식 설치본을 다시 확인하세요.","확인");return;}
        var enabled=NSUserDefaults.StandardUserDefaults.BoolForKey("SUEnableAutomaticChecks");
        var choice=await page.DisplayActionSheetAsync("프로그램 업데이트","닫기",null,"지금 업데이트 확인",enabled?"자동 확인 끄기":"하루 한 번 자동 확인 켜기");
        if(choice=="지금 업데이트 확인")
        {
            // A trial version (published before Apple signing is set up) has no update list on GitHub, so Sparkle could only
            // report an error; the teacher is sent to the download page for the newer trial instead.
            if(await FeedMissing()){if(await page.DisplayAlertAsync("프로그램 업데이트","지금 쓰는 교무톡 Mac은 시험판이라 자동 업데이트가 없습니다. 다운로드 페이지에서 새 시험판을 받아 설치하세요.","다운로드 페이지 열기","닫기"))await Launcher.Default.OpenAsync(new Uri(DownloadPage));return;}
            Send(plugin,sel_registerName("checkForUpdates"));
        }
        else if(choice is "자동 확인 끄기" or "하루 한 번 자동 확인 켜기")Send(plugin,sel_registerName(enabled?"disableAutomaticChecks":"enableAutomaticChecks"));
    }
    const string DownloadPage="https://gyomutalk-downloads.vercel.app/";
    // Only a clear "not there" counts: a network that cannot reach GitHub still gets Sparkle's own message.
    static async Task<bool> FeedMissing()
    {
        if(NSBundle.MainBundle.ObjectForInfoDictionary("SUFeedURL")?.ToString() is not{Length:>0} feed)return true;
        try{using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(10)};using var response=await http.GetAsync(feed,HttpCompletionOption.ResponseHeadersRead);return response.StatusCode==System.Net.HttpStatusCode.NotFound;}
        catch(Exception e)when(e is HttpRequestException or TaskCanceledException){return false;}
    }
    [DllImport("/usr/lib/libobjc.dylib")]static extern IntPtr objc_getClass(string name);
    [DllImport("/usr/lib/libobjc.dylib")]static extern IntPtr sel_registerName(string selector);
    [DllImport("/usr/lib/libobjc.dylib",EntryPoint="objc_msgSend")]static extern IntPtr Send(IntPtr target,IntPtr selector);
    [DllImport("/usr/lib/libobjc.dylib",EntryPoint="objc_msgSend")][return:MarshalAs(UnmanagedType.I1)]static extern bool SendBool(IntPtr target,IntPtr selector);
}
