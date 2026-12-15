using System.Text.Json;
using System.Text.RegularExpressions;
using SchoolMessenger.Contracts;
using SchoolMessenger.Shared;

namespace SchoolMessenger.Mobile;

// As on Windows: web addresses in what teachers read are links that ask before opening, and pictures pasted into a
// message show where they were put. A picture is fetched once and then kept, sealed, in this Mac's message copy.
public sealed partial class MessengerPage
{
    // Words with every address made a link. ink: the words' colour (white on one's own chat bubble).
    void AddLinkedSpans(FormattedString target, string text, Func<Span> style, Color? link = null)
    {
        var at = 0;
        foreach (var (start, length, uri) in MessageText.Links(text))
        {
            if (start > at) { var words = style(); words.Text = text[at..start]; target.Spans.Add(words); }
            var address = style(); address.Text = text.Substring(start, length); address.TextDecorations |= TextDecorations.Underline;
            if (link is not null) address.TextColor = link;
            var tap = new TapGestureRecognizer(); tap.Tapped += async (_, _) => await MacOpenLink(uri); address.GestureRecognizers.Add(tap);
            target.Spans.Add(address); at = start + length;
        }
        if (at < text.Length || target.Spans.Count == 0) { var rest = style(); rest.Text = text[at..]; target.Spans.Add(rest); }
    }
    // The same quarter larger as Text() on the Mac.
    Label LinkedLabel(string text, double size, Color ink, Color? link = null)
    {
        var words = new FormattedString(); AddLinkedSpans(words, text, () => new Span { FontSize = size * 1.25, TextColor = ink }, link);
        return new Label { FormattedText = words, LineBreakMode = LineBreakMode.WordWrap };
    }
    async Task MacOpenLink(Uri uri)
    {
        var page = Navigation.NavigationStack.LastOrDefault() ?? this;
        var real = uri.IdnHost != uri.Host ? $"\n(실제 주소: {uri.Scheme}://{uri.IdnHost})" : "";
        if (!await page.DisplayAlertAsync("링크 열기", $"이 주소를 인터넷 창으로 엽니다.\n\n{uri.AbsoluteUri}{real}\n\n보낸 사람과 주소가 맞는지 확인하세요.", "열기", "취소")) return;
        try { await Launcher.Default.OpenAsync(uri); }
        catch (Exception error) when (error is InvalidOperationException or UriFormatException) { await page.DisplayAlertAsync("링크 열기", "인터넷 창을 열지 못했습니다. 주소를 복사해 직접 열어 주세요.\n\n" + uri.AbsoluteUri, "확인"); }
    }

    static readonly string[] PictureKinds = [".png", ".jpg", ".jpeg", ".gif", ".bmp"];
    static bool IsPicture(string name) => PictureKinds.Contains(System.IO.Path.GetExtension(name).ToLowerInvariant());
    readonly Dictionary<string, Task<byte[]?>> macPictures = new();
    Task<byte[]?> MacPicture(MessengerApi source, string id)
    {
        if (macPictures.TryGetValue(id, out var loading)) return loading;
        return macPictures[id] = Fetch();
        async Task<byte[]?> Fetch()
        {
            try
            {
                if (desktopArchive?.Owner == source) return await desktopArchive.Picture(id);
                var path = source.TemporaryPath(id, "picture.download");
                try { await source.SaveFile(id, path); return new FileInfo(path).Length > MessageArchive.PictureLimit ? null : await File.ReadAllBytesAsync(path); }
                finally { if (File.Exists(path)) File.Delete(path); }
            }
            catch (Exception error) when (error is IOException or HttpRequestException or InvalidOperationException or TaskCanceledException or UnauthorizedAccessException)
            { macPictures.Remove(id); return null; }
        }
    }
    // Where the picture goes: a note while it loads or when it cannot be shown, then the picture. A click opens it large.
    View MacPictureView(MessengerApi source, string id, double width = 520, MacPictureFile? file = null)
    {
        var note = Text("그림 불러오는 중…", 12); note.TextColor = Muted;
        var holder = new ContentView { Content = note, HorizontalOptions = LayoutOptions.Start };
        _ = Show(); return holder;
        async Task Show()
        {
            var bytes = await MacPicture(source, id);
            var size = bytes is null ? default : PictureSize(bytes);
            if (bytes is null || size.Width <= 0) { note.Text = file?.Expired == true ? "보관 기간이 지나 볼 수 없는 그림입니다." : "그림을 불러오지 못했습니다."; if (file is not null) { ToolTipProperties.SetText(holder, file.Name); if (!file.Expired) MacFileMenu(holder, elsewhere => MacReceive(source, file.Id, file.Name, elsewhere)); } return; }
            var shown = Math.Min(width, size.Width);
            var image = new Image { Source = ImageSource.FromStream(() => new MemoryStream(bytes)), Aspect = Aspect.AspectFit, WidthRequest = shown, HeightRequest = shown * size.Height / size.Width, HorizontalOptions = LayoutOptions.Start };
            var tap = new TapGestureRecognizer(); tap.Tapped += async (_, _) => await MacEnlarge(bytes, size, file is null ? null : MacPictureBar(source, file, bytes)); image.GestureRecognizers.Add(tap);
            ToolTipProperties.SetText(image, file is null ? "누르면 크게 봅니다" : "누르면 크게 봅니다 · 오른쪽 클릭: 다운로드, 복사");
            if (file is not null) { image.AutomationId = "mac-chat-picture"; SemanticProperties.SetDescription(image, file.Name); FlyoutBase.SetContextFlyout(image, MacPictureMenu(source, file, bytes)); }
            holder.Content = image;
        }
    }
    static Size PictureSize(byte[] bytes)
    {
        // A file that is not a picture the Mac can read shows the note instead of failing the message.
        try { using var stream = new MemoryStream(bytes); var picture = Microsoft.Maui.Graphics.Platform.PlatformImage.FromStream(stream); return picture is null ? default : new Size(picture.Width, picture.Height); }
        catch (Exception error) when (error is not OutOfMemoryException) { return default; }
    }
    async Task MacEnlarge(byte[] bytes, Size size, View? bar = null)
    {
        var page = DesktopPage("그림");
        var image = new Image { Source = ImageSource.FromStream(() => new MemoryStream(bytes)), Aspect = Aspect.AspectFit, WidthRequest = size.Width, HeightRequest = size.Height };
        ((Grid)page.Content).Add(new ScrollView { Orientation = ScrollOrientation.Both, Content = image }, 0, 1);
        if (bar is not null) ((Grid)page.Content).Add(bar, 0, 2);
        await Navigation.PushAsync(page);
    }
    // A message body as written: its formatting, addresses as links, and its pictures in place.
    View MacBody(string text, MessageFormat? format, MessengerApi source, ISet<string> carried)
    {
        var body = new VerticalStackLayout { Spacing = 8 };
        FormattedString? words = null;
        void Flush() { if (words is null) return; body.Add(new Label { FormattedText = words, LineBreakMode = LineBreakMode.WordWrap }); words = null; }
        if (format is null || !MessageFormatRules.Valid(format, text)) { body.Add(LinkedLabel(text, 16, Navy, Blue)); return body; }
        foreach (var run in MessageFormatRules.Layout(format).SelectMany(p => p.Table is { } found ? [found] : p.Text!))
        {
            if (run.Table is { } table) { Flush(); body.Add(MacTable(table, run.Text)); continue; }
            if (run.Image is { } id && carried.Contains(id)) { Flush(); body.Add(MacPictureView(source, id)); continue; }
            words ??= new FormattedString();
            // Windows sizes are points; the Mac reader shows them a quarter larger, as before.
            AddLinkedSpans(words, run.Text, () =>
            {
                var span = new Span { FontSize = run.Size * 96 / 72 * 1.25, TextColor = run.Color is null ? Navy : Color.FromArgb(run.Color),
                    FontAttributes = (run.Bold ? FontAttributes.Bold : FontAttributes.None) | (run.Italic ? FontAttributes.Italic : FontAttributes.None),
                    TextDecorations = (run.Underline ? TextDecorations.Underline : TextDecorations.None) | (run.Strike ? TextDecorations.Strikethrough : TextDecorations.None) };
                if (run.Highlight is not null) span.BackgroundColor = Color.FromArgb(run.Highlight);
                return span;
            }, run.Color is null ? Blue : null);
        }
        Flush();
        return body;
    }
    // A received table: its columns as wide as the sender had them, wider where the words need it, and a sideways scroll when it does not fit.
    View MacTable(MessageTable table, string text)
    {
        static Color Ink(string? color, Color usual) => color is null ? usual : Color.FromArgb(color);
        static double Wide(string words) => words.Split('\n').Max(line => line.Sum(c => c > 0x2E7F ? 16.5 : 9.5)) + 22;
        var cells = MessageFormatRules.Cells(table, text).ToArray();
        var widths = table.Widths.Select(w => Math.Clamp(w * 1.25, 44, 400)).ToArray();
        foreach (var (_, column, cell, words) in cells) if (cell.Right == 0) widths[column] = Math.Max(widths[column], Math.Min(Wide(words), 220));
        // The lines between cells are the grid itself showing through.
        var grid = new Grid { BackgroundColor = Color.FromArgb("#B8C2CF"), Padding = 1, ColumnSpacing = 1, RowSpacing = 1, HorizontalOptions = LayoutOptions.Start, VerticalOptions = LayoutOptions.Start,
            ColumnDefinitions = new ColumnDefinitionCollection(widths.Select(w => new ColumnDefinition(w)).ToArray()),
            RowDefinitions = new RowDefinitionCollection(table.Rows.Select(_ => new RowDefinition(GridLength.Auto)).ToArray()) };
        foreach (var (row, column, cell, words) in cells)
        {
            var shown = new FormattedString(); var at = 0;
            foreach (var mark in cell.Marks ?? [new MessageMark(cell.Length)])
            {
                if (mark.Length > 0) AddLinkedSpans(shown, words.Substring(at, mark.Length), () =>
                {
                    var span = new Span { FontSize = (mark.Size == 0 ? 14 : mark.Size * 96 / 72) * 1.15, TextColor = Ink(mark.Color, Navy),
                        FontAttributes = (mark.Bold ? FontAttributes.Bold : FontAttributes.None) | (mark.Italic ? FontAttributes.Italic : FontAttributes.None),
                        TextDecorations = (mark.Underline ? TextDecorations.Underline : TextDecorations.None) | (mark.Strike ? TextDecorations.Strikethrough : TextDecorations.None) };
                    if (mark.Highlight is not null) span.BackgroundColor = Color.FromArgb(mark.Highlight);
                    return span;
                }, mark.Color is null ? Blue : null);
                at += mark.Length;
            }
            if (shown.Spans.Count == 0) shown.Spans.Add(new Span { Text = " ", FontSize = 16 });
            var label = new Label { FormattedText = shown, LineBreakMode = LineBreakMode.WordWrap, VerticalOptions = LayoutOptions.Center,
                HorizontalTextAlignment = cell.Align switch { "center" => TextAlignment.Center, "right" => TextAlignment.End, _ => TextAlignment.Start } };
            var box = new Grid { BackgroundColor = Ink(cell.Fill, Colors.White), Padding = new Thickness(9, 5) }; box.Add(label);
            Grid.SetRow(box, row); Grid.SetColumn(box, column); Grid.SetRowSpan(box, cell.Down + 1); Grid.SetColumnSpan(box, cell.Right + 1);
            grid.Children.Add(box);
        }
        return new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = grid, AutomationId = "mac-message-table" };
    }
    // Someone opened a message this teacher sent: a notice with who and which message. 방해 금지 applies as to every notice.
    async Task MacNotifyRead(MessengerApi source, string resource)
    {
        if (!MacReadNotices || resource.Split(':') is not [var id, var reader] || reader == source.Session.GetProperty("user").GetProperty("id").GetString()) return;
        var value = await source.Get("api/messages/" + id + "?peek=true");
        var name = value.GetProperty("recipients").EnumerateArray().Where(r => r.GetProperty("id").GetString() == reader).Select(r => r.GetProperty("name").GetString()).FirstOrDefault();
        if (name is null) return;
        var title = value.GetProperty("message").GetProperty("title").GetString();
        if (string.IsNullOrWhiteSpace(title) && desktopArchive?.Owner == source)
            try { title = desktopArchive.Load(id)?.GetProperty("message").GetProperty("title").GetString(); } catch (InvalidOperationException) { }
        MacNotify(name + " 님이 메시지를 읽었습니다", MessageText.Excerpt(MessageText.Tidy(string.IsNullOrWhiteSpace(title) ? "제목 없는 메시지" : title), 60), "read", id);
    }
    // Deleting takes the message out of this teacher's mailbox on every computer, with this Mac's copy and its pictures.
    // The sender and the other recipients keep theirs; an unread message stays unread for the sender.
    async Task MacDelete(MessengerApi source, string id)
    {
        if (!await DisplayAlertAsync("메시지 삭제", "이 메시지를 내 메시지함에서 삭제할까요?\n\n이 Mac과 내 다른 컴퓨터에서 모두 지워지고 되돌릴 수 없습니다. 보낸 사람과 다른 받는 사람의 메시지함은 그대로입니다.", "삭제", "취소")) return;
        await source.Send("api/messages/" + id + "/delete");
        try { if (desktopArchive?.Owner == source) desktopArchive.Remove(id); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        await DesktopMailbox();
        desktopStatus.Text = "메시지를 삭제했습니다.";
    }
    // Pictures pasted into the Mac editor stand as "[그림 1]", "[그림 2]"; sending puts each picture there.
    static readonly Regex PictureMark = new(@"(\[그림 \d+\])", RegexOptions.CultureInvariant);
    static (string Body, MessageFormat? Format) MacPictureFormat(string text, IReadOnlyDictionary<string, string> pictures)
    {
        var runs = new List<MessageRun>(); var any = false;
        foreach (var part in PictureMark.Split(text))
        {
            if (part.Length == 0) continue;
            if (pictures.TryGetValue(part, out var id)) { runs.Add(new MessageRun(MessageFormatRules.ImageText, Image: id)); any = true; }
            else runs.Add(new MessageRun(part));
        }
        return any ? (string.Concat(runs.Select(r => r.Text)), new MessageFormat(runs.ToArray())) : (text, null);
    }
}
