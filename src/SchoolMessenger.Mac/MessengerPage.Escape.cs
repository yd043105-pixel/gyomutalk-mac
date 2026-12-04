using System.Runtime.CompilerServices;

namespace SchoolMessenger.Mobile;

// Esc goes back from an opened page, like its 닫기 button (on Windows it closes the window). What the teacher was writing
// is asked about first; the message page keeps its own draft. The main screen (rail, chat, surveys) stays.
public sealed partial class MessengerPage
{
    // What a text box held when the teacher first stepped into it.
    static readonly ConditionalWeakTable<InputView, string> macBegan = new();
    // Something unfinished besides typed text, such as swaps moved on the board but not sent.
    static readonly ConditionalWeakTable<Page, Func<bool>> macUnfinished = new();
    static void MacWatchTyping(ContentPage page) => page.DescendantAdded += (_, e) =>
    {
        if (e.Element is InputView box && box is not SearchBar && box.Placeholder?.Contains("검색", StringComparison.Ordinal) != true)
            box.Focused += (_, _) => macBegan.GetValue(box, b => b.Text ?? "");
    };
    bool macEscaping;
    internal bool MacCanEscape => !macEscaping && Navigation.NavigationStack.Count > 1 && Navigation.ModalStack.Count == 0;
    internal bool MacUnsaved(Page page) => page != composer &&
        (macUnfinished.TryGetValue(page, out var unfinished) && unfinished() || page.GetVisualTreeDescendants().OfType<InputView>().Any(box => box.IsVisible && macBegan.TryGetValue(box, out var first) && (box.Text ?? "") != first));
    internal async Task MacEscape(Func<Task<bool>>? ask = null)
    {
        if (!MacCanEscape) return;
        var page = Navigation.NavigationStack[^1]; macEscaping = true;
        try
        {
            if (MacUnsaved(page) && !await (ask?.Invoke() ?? page.DisplayAlertAsync("창 닫기", "쓰던 내용이 있습니다. 닫으면 사라집니다.\n닫을까요?", "닫기", "계속 쓰기"))) return;
            if (Navigation.NavigationStack.LastOrDefault() == page) await Navigation.PopAsync();
        }
        finally { macEscaping = false; }
    }
}
