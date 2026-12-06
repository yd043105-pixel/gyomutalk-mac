namespace SchoolMessenger.Mobile;

// 사용 방법, as on Windows: the timetable manager's work in the order it is done, with the names of the Mac's buttons.
// docs/public/01_관리자_설치와운영.md (시간표 담당) says the same; change both together.
public sealed partial class MessengerPage
{
    static readonly (string Title, string[] Steps)[] MacScheduleSteps =
    [
        ("기초시간표 올리기", [
            "나이스에서 기초시간표 엑셀(.xlsx)을 내려받습니다.",
            "‘교체 신청 현황’ → ‘신청 없이 나이스 파일 게시’에서 파일을 고르고, ‘변경 내용 미리보기’를 확인한 뒤 게시합니다. 게시해야 선생님들께 보입니다."]),
        ("교체하지 않는 과목·시간 확인", [
            "창의적 체험활동(자율·자치활동, 자율활동, 동아리활동, 진로활동)은 처음부터 들어 있습니다. 이 과목은 선생님들이 교체 신청으로 옮길 수 없고 묶음수업 목록에도 나오지 않습니다. 시간표에는 그대로 보입니다.",
            "기초시간표를 올리면 학년 전체가 이 과목인 요일·교시가 ‘교체하지 않는 시간’에 저절로 들어옵니다.",
            "학교에서 쓰는 이름이 다르거나 더 뺄 과목·시간이 있으면 ‘교체 신청 현황’ → ‘교체하지 않는 과목·시간’에서 과목 이름이나 초성으로 찾아 넣습니다."]),
        ("묶음수업 만들기", [
            "여러 반이 같은 시간에 나뉘어 듣는 선택 과목을 묶어 두면, 교체할 때 그 시간 수업이 함께 움직입니다.",
            "‘묶음수업’에서 학년을 고르고, 과목 찾기 칸에 과목 이름이나 초성(예: ㅎㅂ → 화법과 작문)을 치면 맞는 과목이 바로 아래에 나옵니다.",
            "과목을 누르고 함께 움직일 반을 체크합니다. 다른 과목으로 바꿔 가며 이어서 고를 수 있습니다.",
            "묶음 이름을 적고 ‘묶음으로 저장’을 누릅니다."]),
        ("교체 신청 받기", [
            "선생님들은 ‘수업 교체 신청’ 표에서 수업을 맞바꾸거나 ‘교체 도우미’로 교체안을 찾아 신청합니다.",
            "‘교체 신청 현황’의 ‘교체할 수 있는 범위’에서 몇 주 안의 수업끼리 바꿀 수 있는지 정합니다.",
            "신청을 체크하고 ‘선택 신청 승인·게시’를 누르면 시간표에 반영되고 관련 선생님께 알림이 갑니다. 승인할 수 없는 신청은 이유가 보입니다. 반려하고 다시 신청하게 해 주세요."]),
        ("출장 등으로 수업을 비울 때", [
            "‘수업 교체 신청’ → ‘교체 도우미’에서 날짜와 교시를 고릅니다. 다른 선생님도 함께 비우려면 ‘다른 선생님 수업도 함께 비우기’를 체크하고 선생님을 고릅니다.",
            "다른 선생님 수업을 가장 적게 옮기는 교체안부터 보여 줍니다. ‘이 안으로 바꾸기’를 누르고 표에서 확인한 뒤 ‘교체 신청 제출’을 누릅니다."]),
    ];

    async Task MacScheduleGuide()
    {
        var page = DesktopPage("시간표 담당 사용 방법");
        var body = new VerticalStackLayout { Padding = new Thickness(24, 16), Spacing = 10, MaximumWidthRequest = 760 };
        ((Grid)page.Content).Add(new ScrollView { Content = body }, 0, 1);
        body.Add(Text("시간표 담당 사용 방법", 22, true));
        var about = Text("처음 맡았다면 위에서부터 순서대로 하세요.", 13); about.TextColor = Muted; body.Add(about);
        for (var i = 0; i < MacScheduleSteps.Length; i++)
        {
            var (name, lines) = MacScheduleSteps[i];
            var card = new VerticalStackLayout { Spacing = 6 };
            card.Add(Text($"{i + 1}. {name}", 15, true));
            foreach (var line in lines) card.Add(Text("· " + line, 13));
            body.Add(DesktopPanel(card, 16));
        }
        await Navigation.PushAsync(page);
    }
}
