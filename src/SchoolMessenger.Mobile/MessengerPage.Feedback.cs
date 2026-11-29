using SchoolMessenger.Contracts;

namespace SchoolMessenger.Mobile;

public sealed partial class MessengerPage
{
    // Error reports and requests go straight to the makers through the survey (as on Windows); the school server takes none.
    async Task Feedback()
    {
        try{await Launcher.Default.OpenAsync(new Uri(FeedbackSurvey.For(FeedbackSurvey.Mac,AppInfo.Current.VersionString)));}
        catch(Exception){feedback.Text="인터넷 창을 열지 못했습니다. 기본 브라우저가 정해져 있는지 확인하세요.";}
    }
}
