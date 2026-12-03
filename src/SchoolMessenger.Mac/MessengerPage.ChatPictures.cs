using Foundation;
using UIKit;

namespace SchoolMessenger.Mobile;

// A chat picture as a file: saved from its right-click menu or the large view, and copied. It is written from the copy kept
// on this Mac, so it can be saved after the server has deleted the attachment too.
public sealed partial class MessengerPage
{
    internal sealed record MacPictureFile(string Id, string Name, long Size, bool Expired);
    internal const long MacPreviewLimit = 10 * 1_048_576;
    internal async Task<string?> MacSavePicture(MessengerApi source, MacPictureFile file, bool elsewhere = false)
    {
        var bytes = await MacPicture(source, file.Id) ?? throw new IOException("사진을 불러오지 못했습니다. 잠시 뒤 다시 하세요.");
        var path = elsewhere ? source.TemporaryPath(file.Id, file.Name) : MacFiles.FreePath(file.Name);
        await File.WriteAllBytesAsync(path, bytes);
        if (!elsewhere) return path;
        try { await MacFiles.SaveAs(path); } finally { if (File.Exists(path)) File.Delete(path); }
        return null;
    }
    static bool MacCopyPicture(byte[] bytes)
    {
        using var data = NSData.FromArray(bytes); using var image = UIImage.LoadFromData(data);
        if (image is null) return false;
        UIPasteboard.General.Image = image; return true;
    }
    MenuFlyout MacPictureMenu(MessengerApi source, MacPictureFile file, byte[] bytes)
    {
        async Task Keep(bool elsewhere)
        {
            string said;
            try { if (await MacSavePicture(source, file, elsewhere) is not { } path) return; said = MacFiles.Saved(path); }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException) { said = error.Message; }
            if (Navigation.NavigationStack.LastOrDefault() is ContentPage page && page != this) await page.DisplayAlertAsync("다운로드", said, "확인"); else feedback.Text = said;
        }
        var menu = MacFiles.Menu(() => Keep(false), () => Keep(true));
        var copy = new MenuFlyoutItem { Text = "사진 복사" }; copy.Clicked += (_, _) => feedback.Text = MacCopyPicture(bytes) ? "사진을 복사했습니다." : "사진을 복사하지 못했습니다.";
        menu.Insert(2, copy);
        return menu;
    }
    // Under the large picture: its name and the buttons.
    View MacPictureBar(MessengerApi source, MacPictureFile file, byte[] bytes)
    {
        var bar = new Grid { Padding = new Thickness(24, 12), ColumnSpacing = 8, ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto), new(GridLength.Auto) }, BackgroundColor = Surface };
        var said = Text(file.Name + " · " + FileSize(file.Size), 12); said.TextColor = Muted; said.MaxLines = 1; said.LineBreakMode = LineBreakMode.TailTruncation; said.VerticalOptions = LayoutOptions.Center; bar.Add(said);
        var copy = DesktopButton("복사", () => { said.Text = MacCopyPicture(bytes) ? "사진을 복사했습니다. 붙여 넣을 곳에서 ⌘V를 누르세요." : "사진을 복사하지 못했습니다."; return Task.CompletedTask; }); bar.Add(copy, 1);
        var save = DesktopButton("다운로드", async () =>
        {
            try { if (await MacSavePicture(source, file) is { } path) said.Text = MacFiles.Saved(path); }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException) { said.Text = error.Message; }
        }, true); save.AutomationId = "mac-picture-save"; bar.Add(save, 2);
        return bar;
    }
}
