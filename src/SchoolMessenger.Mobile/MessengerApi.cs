using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SchoolMessenger.Contracts;
using SchoolMessenger.Shared;

namespace SchoolMessenger.Mobile;

public sealed class MessengerApi : IDisposable
{
    readonly CookieContainer cookies=new();
    readonly HttpClient http;
    readonly HttpClient transfers;
    readonly string key;
    internal CookieContainer SessionCookies=>cookies;
    public string ProductCode=>(Office?"teacher-":"school-")+(DeviceInfo.Platform==DevicePlatform.MacCatalyst?"macos":DeviceInfo.Platform==DevicePlatform.iOS?"ios":"android");
    public bool Office{get;}
    public Uri Address{get;}
    public JsonElement Session{get;private set;}
    public long AttachmentLimit{get;private set;}=AttachmentLimits.Message;
    public bool Remember{get;set;}
    public event Action? Invalidated;
    // Why the server stopped taking this sign-in (X-Session-Ended), so the sign-in screen can say so; null after a logout.
    public string? Ended { get; private set; }
    public static string EndedText(string? reason)=>reason switch
    {
        "elsewhere"=>"다른 컴퓨터에서 같은 계정으로 로그인해 이 Mac의 로그인이 끝났습니다. 이 Mac에서 계속 쓰려면 다시 로그인하세요. 그러면 그 컴퓨터의 로그인이 끝납니다.",
        "revoked"=>"‘다른 PC 접속’ 목록에서 이 Mac의 로그인을 끝냈습니다. 다시 로그인하세요.",
        "changed"=>"비밀번호나 계정 권한이 바뀌어 다시 로그인해야 합니다.",
        "inactive"=>"사용 중지된 계정입니다. 관리자에게 ‘다시 사용’을 요청하세요.",
        _=>"로그인 기간이 끝났습니다. 다시 로그인하세요."
    };
    // Told over the realtime connection that another computer signed in: stop here at once.
    public void End(string reason){Ended=reason;DeleteShares(ShareFolder());SecureStorage.Default.Remove(key);Session=default;Invalidated?.Invoke();}
    string csrf="";
    public MessengerApi(string address,bool office)
    {
        if(!office)throw new InvalidOperationException("교무톡은 교직원 PC용 서버에만 연결합니다.");
        if(!Uri.TryCreate(address.TrimEnd('/')+"/",UriKind.Absolute,out var uri)||uri.AbsolutePath!="/"||uri.UserInfo.Length>0||uri.Query.Length>0||uri.Fragment.Length>0)throw new InvalidOperationException("학교에서 안내한 서버 기본 주소를 입력하세요.");
        var localDebug=false;
#if DEBUG
        localDebug=uri.Scheme=="http"&&(uri.IsLoopback||uri.Host=="10.0.2.2");
#endif
        if(uri.Scheme!="https"&&!localDebug)throw new InvalidOperationException("서버 주소는 https://로 시작해야 합니다.");
        Address=uri;Office=office;key=SessionKey(uri,office);
#if FAMILY_APP
        if(office)throw new InvalidOperationException("학생·학부모용 학교 앱은 학교 소식 서버만 사용할 수 있습니다.");
#elif TEACHER_APP
        if(!office)throw new InvalidOperationException("교사 앱은 교직원 교무실 서버를 사용하세요.");
#endif
#if IOS || MACCATALYST
        // Default NSURLSession shares native cookies across clients and app restarts.
        // Each school space/account gets private native storage; only our Keychain data restores it.
        using var configuration=Foundation.NSUrlSessionConfiguration.EphemeralSessionConfiguration;
        configuration.URLCredentialStorage=null;
        configuration.TimeoutIntervalForRequest=90;
        configuration.TimeoutIntervalForResource=90;
        var handler=new System.Net.Http.NSUrlSessionHandler(configuration){CookieContainer=cookies,AllowAutoRedirect=false,DisableCaching=true,ServerCertificateCustomValidationCallback=CertificatePins.Callback(uri)};
#else
        var handler=new HttpClientHandler{CookieContainer=cookies,AllowAutoRedirect=false,ServerCertificateCustomValidationCallback=CertificatePins.Callback(uri)};
#endif
        http=new HttpClient(handler){BaseAddress=uri,Timeout=TimeSpan.FromSeconds(90)};
        var transferHandler=new SocketsHttpHandler
        {
            CookieContainer=cookies,AllowAutoRedirect=false,
            SslOptions=new(){RemoteCertificateValidationCallback=(_,certificate,_,errors)=>CertificatePins.Validate(uri,certificate,errors)}
        };
        transfers=new HttpClient(transferHandler){BaseAddress=uri,Timeout=TimeSpan.FromHours(2)};
        foreach(var client in new[]{http,transfers})
        {
            client.DefaultRequestHeaders.Add("X-YY-Product",ProductCode);
            client.DefaultRequestHeaders.Add("X-YY-Version",AppInfo.Current.VersionString);
        }
    }
    public async Task Restore()
    {
        try{var data=await SecureStorage.Default.GetAsync(key);if(data is null)return;foreach(var cookie in JsonSerializer.Deserialize(data,MobileJson.Default.MobileCookieArray)??[])if(cookie.Expires>DateTime.UtcNow)cookies.Add(Address,new Cookie(cookie.Name,cookie.Value,"/"){Expires=cookie.Expires,Secure=Address.Scheme=="https",HttpOnly=true});Remember=true;}
        catch{SecureStorage.Default.Remove(key);}
    }
    static string SessionKey(Uri uri,bool office)=>"session-"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((office?"office:":"portal:")+uri.AbsoluteUri)));
    public static void ForgetRemembered(string address,bool office)
    {
        if(Uri.TryCreate(address.TrimEnd('/')+"/",UriKind.Absolute,out var uri))SecureStorage.Default.Remove(SessionKey(uri,office));
    }
    async Task Persist()
    {
        if(!Remember||Session.ValueKind!=JsonValueKind.Object||!Session.TryGetProperty("user",out var user)||user.ValueKind!=JsonValueKind.Object||
           user.TryGetProperty("activationRequired",out var activation)&&activation.GetBoolean()||user.TryGetProperty("passwordChangeRequired",out var change)&&change.GetBoolean())
        {SecureStorage.Default.Remove(key);return;}
        var name=Office?"SchoolMessenger.Session":"YyAnnouncements.Session";
        var list=cookies.GetCookies(Address).Cast<Cookie>().Where(c=>!c.Expired&&c.Expires>DateTime.Now&&c.Name.StartsWith(name,StringComparison.Ordinal)).Select(c=>new MobileCookie(c.Name,c.Value,c.Expires.ToUniversalTime())).ToArray();
        if(list.Length==0){SecureStorage.Default.Remove(key);return;}
        try{await SecureStorage.Default.SetAsync(key,JsonSerializer.Serialize(list,MobileJson.Default.MobileCookieArray));}
#if MACCATALYST
        catch(Exception error)when(error is not OperationCanceledException)
        {Remember=false;StorageWarning="이 Mac 빌드에서는 키체인에 로그인 정보를 저장하지 못했습니다. 현재 창에서만 로그인됩니다.";}
#else
        catch{throw;}
#endif
    }
    public string? StorageWarning{get;private set;}
    public async Task Refresh()
    {
        var previousShares=ShareFolder();
        var previouslyAuthenticated=Session.ValueKind==JsonValueKind.Object&&Session.GetProperty("user").ValueKind!=JsonValueKind.Null;
        Session=await Get("api/session");csrf=Session.GetProperty("csrfToken").GetString()!;
        AttachmentLimit=Session.TryGetProperty("attachmentLimitBytes",out var limit)&&limit.TryGetInt64(out var bytes)&&bytes is >=AttachmentLimits.Message and <=AttachmentLimits.Maximum?bytes:AttachmentLimits.Message;
        if(Session.GetProperty("user").ValueKind==JsonValueKind.Null){DeleteShares(previousShares);SecureStorage.Default.Remove(key);if(previouslyAuthenticated){Ended??="expired";Invalidated?.Invoke();}}
        else if(Session.GetProperty("user").TryGetProperty("activationRequired",out var initial)&&initial.GetBoolean())SecureStorage.Default.Remove(key);
        else if(Session.GetProperty("user").TryGetProperty("passwordChangeRequired",out var change)&&change.GetBoolean())SecureStorage.Default.Remove(key);
        else await Persist();
        if(Office&&Session.GetProperty("user").ValueKind==JsonValueKind.Object&&!Session.GetProperty("user").TryGetProperty("department",out _)){await Logout();throw new InvalidOperationException("교사 앱에는 교직원 교무실 서버 주소와 교직원 계정을 사용하세요.");}
#if FAMILY_APP
        if(Session.GetProperty("user").ValueKind==JsonValueKind.Object&&(!Session.GetProperty("user").TryGetProperty("role",out var familyRole)||familyRole.GetString() is not("parent" or "student"))){await Logout();throw new InvalidOperationException("학생·학부모용 학교 앱은 학교 소식 서버의 학생·학부모 계정으로 로그인하세요.");}
#endif
    }
    // A dropped connection reads in plain words instead of the operating system's socket text; the exception type stays the same.
    static bool Network(Exception error)=>error is HttpRequestException or TaskCanceledException or TimeoutException;
    static Exception Rephrase(Exception error)=>error is HttpRequestException e
        ?new HttpRequestException("학교 서버에 연결하지 못했습니다. 인터넷 연결을 확인하고 잠시 후 다시 시도하세요.",e.InnerException,e.StatusCode)
        :new TaskCanceledException("학교 서버가 응답하지 않습니다. 잠시 후 다시 시도하세요.",error.InnerException);
    public async Task<JsonElement> Get(string path)
    {try{using var response=await http.GetAsync(path);await Check(response);return await Read(response);}catch(Exception error)when(Network(error)){throw Rephrase(error);}}
    public async Task RefreshAttachmentLimit()
    {
        try
        {
            var limit=(await Get("api/attachments/policy")).GetProperty("maxBytes").GetInt64();
            if(limit is >=AttachmentLimits.Message and <=AttachmentLimits.Maximum)AttachmentLimit=limit;
        }
        catch(MessengerApiRefusal error)when(error.Status==404){}
    }
    public async Task<JsonElement> Send(string path,object? body=null,HttpContent? content=null,HttpMethod? method=null)
    {
        if(csrf.Length==0)await Refresh();using var request=new HttpRequestMessage(method??HttpMethod.Post,path);request.Headers.Add("X-CSRF-TOKEN",csrf);var payload=body??new MobileEmpty();request.Content=content??JsonContent.Create(payload,MobileJson.Default.GetTypeInfo(payload.GetType())??throw new InvalidOperationException("지원하지 않는 요청입니다."));
        HttpResponseMessage response;try{response=await (content?.Headers.ContentType?.MediaType=="application/octet-stream"?transfers:http).SendAsync(request);}catch(Exception error)when(Network(error)){throw Rephrase(error);}
        using var _=response;await Check(response);var value=await Read(response);await Persist();return value;
    }
    public async Task Login(string username,string password,bool remember)
    {Remember=remember;await Refresh();await Send("api/login",new MobileLogin(username,password,remember));await Refresh();}
    public async Task Logout()
    {var folder=ShareFolder();try{await Send("api/logout");}finally{DeleteShares(folder);SecureStorage.Default.Remove(key);foreach(Cookie c in cookies.GetCookies(Address))c.Expired=true;Session=default;Ended=null;Invalidated?.Invoke();}}
    public async Task<JsonElement> Upload(FileResult file,bool external,string kind="notice",bool submission=false)
    {
        using var content=new MultipartFormDataContent();if(!Office)content.Add(new StringContent(Guid.NewGuid().ToString("N")),"clientId");
        var stream=await file.OpenReadAsync();
        try
        {
            if(Office&&!external&&stream.CanSeek&&stream.Length>AttachmentLimits.LegacyFile)
            {
                if(submission)throw new InvalidOperationException("제출 파일은 한 개당 100MB까지입니다.");
                if(stream.Length>AttachmentLimit)throw new InvalidOperationException($"파일당 {AttachmentLimits.Label(AttachmentLimit)}까지 첨부할 수 있습니다.");
                using var raw=new StreamContent(stream);raw.Headers.ContentType=new("application/octet-stream");
                raw.Headers.ContentLength=stream.Length;
                raw.Headers.Add(AttachmentLimits.NameHeader,Uri.EscapeDataString(Path.GetFileName(file.FileName)));
                return await Send("api/attachments",content:raw);
            }
            if(external)
            {
                if(Path.GetExtension(file.FileName).ToLowerInvariant() is not(".png"or".jpg"or".jpeg"))throw new InvalidOperationException("학교 공지는 JPG·PNG 이미지로 올려주세요.");
                var image=await ReadNoticeImage(stream);await stream.DisposeAsync();stream=new MemoryStream(image,false);
            }
            if(external)content.Add(new StringContent(kind),"kind");
            content.Add(new StreamContent(stream),"file",file.FileName);return await Send(external&&Office?"api/external-announcements/attachments":"api/attachments",content:content);
        }
        finally{await stream.DisposeAsync();}
    }
    static async Task<byte[]> ReadNoticeImage(Stream stream)
    {
        using var output=new MemoryStream();var buffer=new byte[8192];int count;
        while((count=await stream.ReadAsync(buffer))>0){if(output.Length+count>200_000)throw new InvalidOperationException("학교 공지 이미지는 한 장당 200KB(0.2MB)까지입니다.");output.Write(buffer,0,count);}
        if(output.Length==0)throw new InvalidOperationException("빈 이미지는 올릴 수 없습니다.");return output.ToArray();
    }
    public async Task<byte[]> NoticeImage(string id)
    {
        for(var attempt=0;;attempt++)
        {
        using var request=new HttpRequestMessage(HttpMethod.Get,"api/attachments/"+id+"/view");request.Headers.CacheControl=new(){NoStore=true};
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead);
        if(response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable&&attempt<5)
        {response.Dispose();await Task.Delay(TimeSpan.FromSeconds(Math.Min(30,2<<attempt))+TimeSpan.FromMilliseconds(Random.Shared.Next(200,1200)));continue;}
        await Check(response);
        if(response.Content.Headers.ContentLength>200_000||response.Content.Headers.ContentType?.MediaType is not("image/png"or"image/jpeg"))throw new InvalidOperationException("학교 공지 이미지 형식을 확인하세요.");
        await using var stream=await response.Content.ReadAsStreamAsync();return await ReadNoticeImage(stream);
        }
    }
    public async Task ShareFile(string id,string name,Action<AttachmentProgress>? progress=null,CancellationToken cancellation=default)
    {
        if(!Guid.TryParseExact(id,"N",out _))throw new InvalidOperationException("첨부파일 번호를 확인하세요.");
        var folder=ShareFolder();Directory.CreateDirectory(folder);
        var path=Path.Combine(folder,id+"-"+Path.GetFileName(name));
        await AttachmentDownload.Save(transfers,"api/attachments/"+id+"/download",Session.GetProperty("user").GetProperty("id").GetString()!,path,Check,progress,cancellation);
        await Share.Default.RequestAsync(new ShareFileRequest("첨부 저장·공유",new ShareFile(path)));
    }
    // Downloads an attachment to the given path, resuming a paused download of the same file to the same place.
    public async Task SaveFile(string id,string path,Action<AttachmentProgress>? progress=null,CancellationToken cancellation=default)
    {
        if(!Guid.TryParseExact(id,"N",out _))throw new InvalidOperationException("첨부파일 번호를 확인하세요.");
        await AttachmentDownload.Save(transfers,"api/attachments/"+id+"/download",Session.GetProperty("user").GetProperty("id").GetString()!,path,Check,progress,cancellation);
    }
    // A private place for a file that is then copied wherever the teacher chooses.
    public string TemporaryPath(string id,string name){var folder=ShareFolder();Directory.CreateDirectory(folder);return Path.Combine(folder,id+"-"+Path.GetFileName(name));}
    public async Task SaveDownload(string route,string path,long limit)
    {
        using var response=await http.GetAsync(route,HttpCompletionOption.ResponseHeadersRead);await Check(response);
        if(response.Content.Headers.ContentLength>limit)throw new InvalidOperationException("파일이 너무 큽니다.");
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".part";
        try{await using(var output=File.Create(temporary))await response.Content.CopyToAsync(output);File.Move(temporary,path,true);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    public async Task ShareDownload(string route,string name,long limit)
    {
        using var response=await http.GetAsync(route,HttpCompletionOption.ResponseHeadersRead);await Check(response);
        if(response.Content.Headers.ContentLength>limit)throw new InvalidOperationException("파일이 너무 큽니다.");
        var folder=ShareFolder();Directory.CreateDirectory(folder);var path=Path.Combine(folder,Guid.NewGuid().ToString("N")+"-"+Path.GetFileName(name));
        try{await using(var output=File.Create(path))await response.Content.CopyToAsync(output);await Share.Default.RequestAsync(new ShareFileRequest("첨부 저장·공유",new ShareFile(path)));}
        catch{if(File.Exists(path))File.Delete(path);throw;}
        // Android returns when the chooser opens; deleting here would break the selected recipient's stream.
    }
    public static void CleanupShares()
    {
        var folder=Path.Combine(FileSystem.CacheDirectory,"yy-share");if(!Directory.Exists(folder))return;
        foreach(var file in Directory.EnumerateFiles(folder,"*",SearchOption.AllDirectories))if(File.GetLastWriteTimeUtc(file)<DateTime.UtcNow.AddDays(-1))try{File.Delete(file);}catch(IOException){}
    }
    string ShareFolder()=>Path.Combine(FileSystem.CacheDirectory,"yy-share",key,Session.ValueKind==JsonValueKind.Object&&Session.GetProperty("user").ValueKind==JsonValueKind.Object?Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Session.GetProperty("user").GetProperty("id").GetString()!))):"anonymous");
    static void DeleteShares(string folder){if(!Directory.Exists(folder))return;foreach(var file in Directory.EnumerateFiles(folder))try{File.Delete(file);}catch(IOException){}}
    async Task Check(HttpResponseMessage response)
    {
        if(response.Headers.TryGetValues("X-Session-Ended",out var ended))Ended=ended.FirstOrDefault();
        if(response.IsSuccessStatusCode)return;if(response.StatusCode==HttpStatusCode.Unauthorized){Ended??="expired";DeleteShares(ShareFolder());SecureStorage.Default.Remove(key);Session=default;Invalidated?.Invoke();}
        // 404/405 with no reason of the server's own: no such address, so the school server is older than this program.
        string message=(int)response.StatusCode switch{401=>EndedText(Ended),403=>"승인된 계정과 담당 학급 권한을 확인하세요.",429=>"요청이 많습니다. 잠시 후 다시 시도하세요.",404 or 405=>"학교 서버가 아직 이 기능이 없는 이전 버전입니다. 서버 PC가 새 버전으로 업데이트되면(보통 그날 밤) 쓸 수 있습니다.",_=>"서버 연결·학교 접속 권한을 확인하세요."};
        try{var data=await response.Content.ReadFromJsonAsync(MobileJson.Default.JsonElement);if(data.TryGetProperty("error",out var error))message=error.GetString()??message;}catch(JsonException){}
        throw new MessengerApiRefusal((int)response.StatusCode,message);
    }
    static async Task<JsonElement> Read(HttpResponseMessage response){var text=await response.Content.ReadAsStringAsync();if(string.IsNullOrEmpty(text))return default;using var document=JsonDocument.Parse(text);return document.RootElement.Clone();}
    public void Dispose(){transfers.Dispose();DeleteShares(ShareFolder());http.Dispose();}
}
// The server answered and refused; callers that retry later can tell this apart from a network failure.
public sealed class MessengerApiRefusal(int status,string message):InvalidOperationException(message)
{
    public int Status{get;}=status;
}
internal record MobileCookie(string Name,string Value,DateTime Expires);
internal record MobileLogin(string Username,string Password,bool RememberLogin);
internal record MobilePasswordChange(string CurrentPassword,string NewPassword);
internal record MobileEmpty;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MobileCookie[]))]
[JsonSerializable(typeof(MobileLogin))]
[JsonSerializable(typeof(MobilePasswordChange))]
[JsonSerializable(typeof(MobileEmpty))]
[JsonSerializable(typeof(StaffActivation))]
[JsonSerializable(typeof(OfficeEventRequest))]
[JsonSerializable(typeof(OfficeRoomRequest))]
[JsonSerializable(typeof(OfficeBookingRequest))]
[JsonSerializable(typeof(OfficeRevision))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(RosterFolders))]
[JsonSerializable(typeof(MessageFormat))]
[JsonSerializable(typeof(TimetableSwapPlanRequest))]
[JsonSerializable(typeof(TimetableSwapOptionsRequest))]
[JsonSerializable(typeof(TimetableSwapOption[]))]
[JsonSerializable(typeof(TimetableBundleRule))]
[JsonSerializable(typeof(TimetableBundleRule[]))]
[JsonSerializable(typeof(TimetableBaseLesson[]))]
[JsonSerializable(typeof(TimetableSwapPlan))]
[JsonSerializable(typeof(TimetableSwapCreate))]
[JsonSerializable(typeof(TimetableSwapDecision))]
[JsonSerializable(typeof(TimetableSwap[]))]
[JsonSerializable(typeof(TimetableBundle))]
[JsonSerializable(typeof(TimetableBundle[]))]
[JsonSerializable(typeof(TimetablePreviewRequest))]
[JsonSerializable(typeof(TimetableCommit))]
[JsonSerializable(typeof(TimetableDay))]
[JsonSerializable(typeof(TimetableUnavailableUpdate))]
[JsonSerializable(typeof(TimetableSuggestionRequest))]
[JsonSerializable(typeof(TimetableUntangleRequest))]
[JsonSerializable(typeof(TimetableSwapDataRequest))]
[JsonSerializable(typeof(TimetableSwapData))]
[JsonSerializable(typeof(TimetableSuggestion[]))]
[JsonSerializable(typeof(TimetableLink[]))]
[JsonSerializable(typeof(TimetableFixedTime[]))]
[JsonSerializable(typeof(string[]))]
internal partial class MobileJson:JsonSerializerContext;
