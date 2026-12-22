using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Maui.Controls.Shapes;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Mobile;

// The whole-school board, as on Windows: teachers down the side, the week's periods across. Picking a lesson lights
// every lesson it can trade places with; the server works those out, so the board never offers a refused trade.
public sealed partial class MessengerPage
{
    // The same twenty pastels as Windows (TimetableWindow.Board.cs), in the same order: no greens (green means "you
    // can swap here") and no yellows (a changed cell), every pair at least 9 apart in CIE Lab.
    static readonly string[] BundlePalette =
    [
        "#9DEDF1", "#EAB6ED", "#F4AFB6", "#9DE0F1", "#F4AFF4", "#F4B9AF", "#AECCE0", "#F1C6EF", "#F1D1C6", "#9DC7F1",
        "#F4AFD5", "#F1BA9D", "#AFC0F4", "#F9D2E6", "#E0CCAE", "#D2CBEB", "#EDB6CC", "#9DF1E0", "#D1C1F6", "#E6BCC1",
    ];
    static readonly Color SwapOption = Color.FromArgb("#CFEFD9"), SwapPick = Color.FromArgb("#C9DAFB");
    // Orange, as on Windows: a lesson left at the same time as another of its teacher, and a trade that would do that.
    static readonly Color SwapOverlap = Color.FromArgb("#FBC9A6"), SwapTangle = Color.FromArgb("#FEF1DC");
    static readonly CultureInfo KoreanCulture = CultureInfo.GetCultureInfo("ko-KR");
    // Bundles take the palette in the order of their names, as on Windows, so a bundle has one colour on both.
    static Dictionary<string, Color> BundleColors(IEnumerable<string> names)
    {
        var map = new Dictionary<string, Color>();
        foreach (var name in names.Distinct().Order(StringComparer.Create(KoreanCulture, false)))
            map[name] = Color.FromArgb(BundlePalette[map.Count % BundlePalette.Length]);
        return map;
    }
    static async Task<Dictionary<string, Color>> LoadBundleColors(MessengerApi source)
    {
        var names = new List<string>();
        foreach (var path in new[] { "api/timetable/bundle-rules", "api/timetable/bundles" })
        {
            // A server without one of the two lists simply gives no names from it.
            try { names.AddRange((await source.Get(path)).EnumerateArray().Select(b => b.GetProperty("name").GetString() ?? "").Where(n => n.Length > 0)); }
            catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or KeyNotFoundException) { }
        }
        return BundleColors(names);
    }
    static string BoardClass(string name) { var m = Regex.Match(name, @"(\d+)\s*학년\s*(\d+)\s*반"); return m.Success ? m.Groups[1].Value + "-" + m.Groups[2].Value : name; }
    static string BoardTeacher(TimetableSlot lesson) => lesson.TeacherId.Length > 0 ? lesson.TeacherId : "name:" + lesson.TeacherName;
    static string BoardDay(string date) => DateTime.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToString("M.d(ddd)", KoreanCulture);

    sealed class SwapBoard
    {
        public DateTime Week;
        public bool All, Assume, Busy, Marking;
        public string Reason = "";
        // Other teachers' lessons 교체 도우미 empties with the teacher's own, sent with the request.
        public TimetablePosition[]? Vacated;
        public string? RequestId;
        public string[] Dependencies = [];
        public readonly List<(TimetableSwapOption Option, string Label)> Moves = [];
        public TimetableSwapPlan? Plan;
        public TimetablePlanSlot? Pick;
        // A lesson picked in one week and carried to another with ‹ ›, to trade with a lesson there (as on Windows).
        public TimetablePlanSlot? Carry;
        public Button? CarryChip;
        public Dictionary<TimetablePosition, TimetableSwapOption> Options = [];
        public readonly Dictionary<TimetablePosition, Label> Cells = [];
        public readonly Dictionary<Label, (string Kind, Color? Bundle)> Paint = [];
        public Dictionary<string, Color> Bundles = [];
        // Every lesson the board or the picker has shown for the request as it stands, to name the trades in the record.
        public readonly Dictionary<TimetablePosition, TimetableSlot> Known = [];
        // The lessons and rules of this week to two weeks after it, sent once by the server, per set of waiting requests
        // counted as approved; the search for trades runs on this Mac (SwapEngine, as on Windows).
        public readonly Dictionary<string, TimetableSwapData> Data = [];
        public bool DataMissing;
        public bool Manager;
        public string[] Dates => Enumerable.Range(0, 5).Select(i => Week.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
        public TimetableExchange[]? Exchanges => Moves.Count == 0 ? null : Moves.SelectMany(m => m.Option.Exchanges).ToArray();
    }

    async Task MacSwapBoard(MessengerApi source, DateTime selected, bool manager)
    {
        var state = new SwapBoard { Week = selected.Date.AddDays(-((int)selected.DayOfWeek + 6) % 7), Manager = manager };
        var page = DesktopPage("수업 교체 신청");
        macUnfinished.Add(page, () => state.Moves.Count > 0);
        var host = new ContentView { Padding = new Thickness(20, 12, 20, 14) };
        ((Grid)page.Content).Add(host, 0, 1);
        var status = Text("", 12); status.TextColor = Muted; status.MaxLines = 2; status.LineBreakMode = LineBreakMode.TailTruncation;
        async Task Act(Func<Task> action)
        {
            if (state.Busy || !MacScheduleActive(source)) return;
            state.Busy = true; host.IsEnabled = false;
            try { await action(); }
            catch (Exception error) { if (MacScheduleActive(source)) status.Text = error is HttpRequestException ? "학교 서버에 연결하지 못했습니다." : error.Message; }
            finally { state.Busy = false; host.IsEnabled = true; }
        }
        async Task Load()
        {
            state.Bundles = await LoadBundleColors(source);
            var requests = (await source.Get("api/timetable/swaps")).Deserialize(MobileJson.Default.TimetableSwapArray)!;
            var pending = requests.Where(s => s.Status == "pending").ToArray();
            state.Dependencies = state.Assume ? pending.Select(s => s.Id).Order(StringComparer.Ordinal).ToArray() : [];
            state.Plan = (await source.Send("api/timetable/swap-plan", new TimetableSwapPlanRequest(state.Dates, state.Dependencies, state.Exchanges)))
                .Deserialize(MobileJson.Default.TimetableSwapPlan)!;
            if (!MacScheduleActive(source)) return;
            state.Pick = null; state.Options = []; state.Cells.Clear(); state.Paint.Clear();
            // A new request starts from the timetable as it is now.
            if (state.Moves.Count == 0) state.Data.Clear();
            state.Known.Clear(); foreach (var slot in state.Plan.Slots) state.Known[slot.Position] = slot.Lesson;
            var unplaced = await Unplaced();
            host.Content = Arrange(pending, unplaced);
            // Coming back to the week of the carried lesson picks it there as usual; in another week it offers that week's lessons.
            if (state.Carry is { } carry)
            {
                if (!state.Dates.Contains(carry.Position.Date)) await PickLesson(carry);
                else
                {
                    state.Carry = null;
                    if (state.Plan.Slots.FirstOrDefault(s => s.Position == carry.Position) is { } here) await PickLesson(here);
                }
            }
        }
        void Repaint(Label cell)
        {
            var (kind, bundle) = state.Paint[cell];
            cell.BackgroundColor = kind switch { "option" => SwapOption, "overlapOption" => SwapTangle, "pick" => SwapPick, "overlap" => SwapOverlap, "changed" => ChangeTint, "blocked" => Subtle, "fixed" => FixedTint, _ => bundle ?? (kind == "mine" ? Pale : Surface) };
        }
        void ClearPick() { state.Pick = null; state.Options = []; foreach (var cell in state.Paint.Keys) Repaint(cell); }
        async Task PickLesson(TimetablePlanSlot slot)
        {
            ClearPick();
            var what = $"{slot.Lesson.ClassName} {BoardDay(slot.Position.Date)} {slot.Position.Period}교시 {slot.Lesson.Subject}";
            if (PickRefusal(slot, what) is { } refusal) { status.Text = refusal; return; }
            var away = !state.Dates.Contains(slot.Position.Date);
            var monday = DateTime.ParseExact(slot.Position.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture); monday = monday.AddDays(-((int)monday.DayOfWeek + 6) % 7);
            if (away && state.Plan?.SwapWeeks is { } allowed && Math.Abs((monday - state.Week).Days) / 7 > allowed)
            { status.Text = what + (allowed == 0 ? ": 이 학교는 같은 주의 수업끼리만 바꿀 수 있습니다." : $": 이 학교는 {allowed}주 안의 수업끼리만 바꿀 수 있습니다. ‹ ›로 가까운 주로 돌아가세요."); return; }
            var options = await LocalEngine(state.Dependencies, state.Exchanges) is { } local ? local.Options(slot.Position, state.Dates)
                : (await source.Send("api/timetable/swap-options", new TimetableSwapOptionsRequest(state.Dates, state.Dependencies, state.Exchanges, slot.Position, true)))
                    .Deserialize(MobileJson.Default.TimetableSwapOptionArray)!;
            if (!MacScheduleActive(source)) return;
            state.Pick = slot; state.Options = options.ToDictionary(o => o.Target);
            if (state.Cells.TryGetValue(slot.Position, out var picked)) picked.BackgroundColor = SwapPick;
            foreach (var option in options) if (state.Cells.TryGetValue(option.Target, out var cell)) cell.BackgroundColor = option.Overlap ? SwapTangle : SwapOption;
            var hidden = options.Count(o => !state.Cells.ContainsKey(o.Target));
            var clean = options.Count(o => !o.Overlap && state.Cells.ContainsKey(o.Target)); var tangled = options.Length - hidden - clean;
            var further = !away && state.Plan?.SwapWeeks is > 0 ? " 다음 주 수업과 바꾸려면 이 수업을 고른 채 ‘›’를 누르세요." : "";
            status.Text = options.Length == 0
                ? what + (away ? ": 이 주에는 바꿀 수 있는 수업이 없습니다. 지난 수업이거나 수업 불가로 표시된 시간입니다. 다른 주로 넘기거나 ✕로 고른 수업을 놓으세요."
                    : ": 이번 주에는 바꿀 수 있는 수업이 없습니다. 지난 수업이거나 수업 불가로 표시된 시간입니다." + (further.Length > 0 ? further : " 다른 주를 확인하거나 ‘교체 도우미’를 써 보세요."))
                : what + (clean > 0 ? $": 초록색 {clean}칸과 바로 바꿀 수 있습니다." : ":") + (tangled > 0 ? $" 주황 {tangled}칸은 바꾸면 수업이 겹쳐 하나를 더 옮겨야 합니다." : "") +
                  (hidden > 0 ? $" ‘모든 선생님 보기’를 켜면 {hidden}칸이 더 보입니다." : "") + further;
        }
        // picker: the trade was chosen in 바꿀 시간 고르기; a lesson it leaves without a time of its own is offered next.
        async Task Apply(TimetableSwapOption option, ContentPage? picker = null)
        {
            if ((state.Exchanges?.Length ?? 0) + option.Exchanges.Length > 30)
                throw new InvalidOperationException("한 번에 신청할 수 있는 교체는 30쌍까지입니다. 지금까지 바꾼 내용을 먼저 신청하세요.");
            state.Moves.Add((option, MoveLabel(option)));
            state.RequestId = null; state.Carry = null;
            if (picker is not null && Navigation.NavigationStack.LastOrDefault() == picker) await Navigation.PopAsync();
            await Load();
            if (picker is not null && (await Unplaced()).Lessons is { Length: > 0 } waiting)
            {
                await Picker(waiting[0], $"맞바꿨습니다. 같은 시간에 겹친 수업 {waiting.Length}개의 자리를 정해야 합니다. ‘자동으로 정리해 보기’도 쓸 수 있습니다.");
                return;
            }
            status.Text = Tangle() is { } tangle ? "수업을 맞바꿨습니다. " + tangle
                : option.Exchanges.Length > 1 ? $"수업을 맞바꿨습니다. 묶음수업 {option.Exchanges.Length}개 학급이 함께 움직였습니다." : "수업을 맞바꿨습니다. 아래 ‘변경 기록’을 확인한 뒤 신청하세요.";
        }
        // Who is left with two lessons at once by the trades so far, or null when the request can be sent.
        string? Tangle()
        {
            if (state.Plan?.Overlaps is not { Length: > 0 } overlaps) return null;
            var lessons = state.Plan.Slots.ToDictionary(s => s.Position, s => s.Lesson);
            var who = overlaps.Select(p => lessons.TryGetValue(p, out var l) ? $"{l.TeacherName} 선생님 {BoardDay(p.Date)} {p.Period}교시" : "").Where(t => t.Length > 0).Distinct().Take(3);
            return string.Join(", ", who) + " 수업이 겹칩니다(주황 칸). 아래 ‘자리 못 잡은 수업’에서 자리를 정하거나 ‘자동으로 정리해 보기’를 누르면 신청할 수 있습니다.";
        }

        // ── 바꿀 시간 고르기, as on Windows (TimetableWindow.Picker.cs) ──
        static DateTime MondayOf(DateTime day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
        static DateTime DayOf(string date) => DateTime.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        // The lesson's own week and as many weeks around it as the school allows, from this week on, today included.
        string[] PickerDates(TimetablePosition at)
        {
            var weeks = Math.Clamp(state.Plan?.SwapWeeks ?? 2, 0, 4);
            var today = DateTime.UtcNow.AddHours(9).Date;
            var pickMonday = MondayOf(DayOf(at.Date));
            var first = pickMonday.AddDays(-7 * weeks); if (first < MondayOf(today)) first = MondayOf(today);
            var dates = new List<string>();
            for (var monday = first; monday <= pickMonday.AddDays(7 * weeks); monday = monday.AddDays(7))
                for (var d = 0; d < 5; d++)
                    if (monday.AddDays(d) >= today) dates.Add(monday.AddDays(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            return dates.Take(25).ToArray();
        }
        // Another teacher's lesson may be moved only while the request leaves it at the same time as another of its teacher.
        string? PickRefusal(TimetablePlanSlot slot, string what)
        {
            var moved = (state.Exchanges ?? []).Any(e => e.First == slot.Position || e.Second == slot.Position);
            var untangling = !moved && (state.Plan?.Overlaps ?? []).Contains(slot.Position);
            if (!slot.Mine && !state.Manager && slot.BundleName is null && !untangling) return "내 수업만 옮길 수 있습니다. 내 수업은 파란색으로 표시됩니다.";
            if (slot.Fixed && !state.Manager) return what + ": 시간표 담당자가 정한 ‘교체하지 않는 시간’(창의적 체험활동 등)이라 바꿀 수 없습니다. 꼭 바꿔야 하면 시간표 담당자에게 요청하세요.";
            return null;
        }
        static string LessonName(TimetablePosition at, TimetableSlot lesson) =>
            $"{BoardDay(at.Date)} {BoardClass(lesson.ClassName)} {at.Period}교시 {lesson.Subject}" + (lesson.TeacherName.Length > 0 ? $" · {lesson.TeacherName}" : "");
        async Task<SwapEngine?> LocalEngine(string[] dependencies, TimetableExchange[]? exchanges)
        {
            if (state.DataMissing) return null;
            var key = string.Join(",", dependencies);
            if (!state.Data.TryGetValue(key, out var data))
            {
                try { data = state.Data[key] = (await source.Send("api/timetable/swap-data", new TimetableSwapDataRequest(dependencies))).Deserialize(MobileJson.Default.TimetableSwapData)!; }
                catch (MessengerApiRefusal refusal) when (refusal.Status is 404 or 405) { state.DataMissing = true; return null; }
            }
            var engine = new SwapEngine(data);
            if (!engine.Draft(exchanges)) { state.Data.Remove(key); throw new InvalidOperationException("그사이 시간표가 바뀌었습니다. ‘모두 되돌리기’를 누른 뒤 다시 고르세요."); }
            foreach (var (position, lesson) in engine.Lessons) state.Known[position] = lesson;
            return engine;
        }
        static string[] EngineDates(SwapEngine engine, TimetablePosition at) => engine.Data.Dates.Where(d => engine.Within(at, at with { Date = d })).ToArray();
        async Task<TimetableSwapPlan> PlanOf(string[] dates, string[]? classes, TimetableExchange[]? exchanges) =>
            (await source.Send("api/timetable/swap-plan", new TimetableSwapPlanRequest(dates, state.Dependencies, exchanges, classes))).Deserialize(MobileJson.Default.TimetableSwapPlan)!;
        // The lessons left at the same time as another lesson of their teacher that can still move, and whether two moved
        // lessons now clash (then only undoing a trade helps).
        async Task<(TimetablePlanSlot[] Lessons, bool Stuck)> Unplaced()
        {
            var overlaps = state.Plan?.Overlaps ?? [];
            if (overlaps.Length == 0) return ([], false);
            var changed = (state.Exchanges ?? []).SelectMany(e => new[] { e.First, e.Second }).ToHashSet();
            var movable = overlaps.Where(p => !changed.Contains(p)).Distinct().ToArray();
            if (movable.Length == 0) return ([], true);
            if (await LocalEngine(state.Dependencies, state.Exchanges) is { } local)
                return (local.Slots(movable.Select(p => p.ClassId).Distinct()).Where(s => movable.Contains(s.Position))
                    .OrderBy(s => s.Position.Date, StringComparer.Ordinal).ThenBy(s => s.Position.Period).ToArray(), false);
            var plan = await PlanOf(movable.Select(p => p.Date).Distinct().Order(StringComparer.Ordinal).Take(25).ToArray(), movable.Select(p => p.ClassId).Distinct().ToArray(), state.Exchanges);
            foreach (var slot in plan.Slots) state.Known[slot.Position] = slot.Lesson;
            return (plan.Slots.Where(s => movable.Contains(s.Position)).OrderBy(s => s.Position.Date, StringComparer.Ordinal).ThenBy(s => s.Position.Period).ToArray(), false);
        }
        string MoveLabel(TimetableSwapOption option)
        {
            var slots = new Dictionary<TimetablePosition, TimetableSlot>(state.Known);
            foreach (var s in state.Plan?.Slots ?? []) slots[s.Position] = s.Lesson;
            if (state.Pick is { } picked) slots.TryAdd(picked.Position, picked.Lesson);
            string Lesson(TimetablePosition p) => slots.TryGetValue(p, out var l) ? $"{p.Period}교시 {l.Subject}({l.TeacherName})" : p.Period + "교시";
            string Line(TimetableExchange e) => $"{BoardDay(e.First.Date)} {(slots.TryGetValue(e.First, out var l) ? l.ClassName : "")} {Lesson(e.First)}  ↔  " +
                (e.Second.Date == e.First.Date ? "" : BoardDay(e.Second.Date) + " ") + Lesson(e.Second);
            return string.Join("\n", option.Exchanges.Select((e, i) => (i == 0 ? "" : "함께 이동(묶음) · ") + Line(e)));
        }
        // The server finds the fewest further trades that give every waiting lesson a time; they join the record one by one.
        async Task AutoUntangle(ContentPage? from)
        {
            var (lessons, stuck) = await Unplaced();
            if (stuck || lessons.Length == 0) { status.Text = stuck ? "바꾼 수업끼리 겹쳐 자동으로 정리할 수 없습니다. 마지막 변경을 되돌리세요." : "자리 못 잡은 수업이 없습니다."; return; }
            TimetableSwapOption[] steps;
            if (await LocalEngine(state.Dependencies, state.Exchanges) is { } local)
            {
                status.Text = "정리할 방법을 찾는 중…";
                steps = await Task.Run(() => local.Untangle());
                // Each trade is named from the timetable as the trades before it leave it.
                var named = await LocalEngine(state.Dependencies, state.Exchanges);
                foreach (var step in steps)
                {
                    foreach (var (position, lesson) in named!.Lessons) state.Known[position] = lesson;
                    state.Moves.Add((step, "자동 정리 · " + MoveLabel(step)));
                    named.Try(step.Exchanges, teachers: false);
                }
                if (steps.Length > 0)
                {
                    state.RequestId = null; state.Carry = null;
                    if (from is not null && Navigation.NavigationStack.LastOrDefault() == from) await Navigation.PopAsync();
                    await Load();
                    status.Text = Tangle() is { } left ? $"{steps.Length}번 더 바꿨지만 아직 겹친 수업이 있습니다. " + left : $"자동으로 {steps.Length}번 더 바꿔 모든 수업이 자리를 잡았습니다. 아래 변경 기록을 확인한 뒤 신청하세요.";
                    return;
                }
            }
            else
            {
                var dates = lessons.SelectMany(l => PickerDates(l.Position)).Distinct().Order(StringComparer.Ordinal).Take(25).ToArray();
                steps = (await source.Send("api/timetable/swap-untangle", new TimetableUntangleRequest(dates, state.Dependencies, state.Exchanges!))).Deserialize(MobileJson.Default.TimetableSwapOptionArray)!;
            }
            if (steps.Length == 0) { status.Text = "자동으로 정리할 방법을 찾지 못했습니다. 자리 못 잡은 수업을 하나씩 눌러 직접 고르거나, 마지막 변경을 되돌려 다른 시간을 고르세요."; return; }
            foreach (var step in steps)
            {
                var ends = step.Exchanges.SelectMany(e => new[] { e.First, e.Second }).ToArray();
                var plan = await PlanOf(ends.Select(p => p.Date).Distinct().ToArray(), ends.Select(p => p.ClassId).Distinct().ToArray(), state.Exchanges);
                foreach (var slot in plan.Slots) state.Known[slot.Position] = slot.Lesson;
                state.Moves.Add((step, "자동 정리 · " + MoveLabel(step)));
            }
            state.RequestId = null; state.Carry = null;
            if (from is not null && Navigation.NavigationStack.LastOrDefault() == from) await Navigation.PopAsync();
            await Load();
            status.Text = Tangle() is { } tangle ? $"{steps.Length}번 더 바꿨지만 아직 겹친 수업이 있습니다. " + tangle
                : $"자동으로 {steps.Length}번 더 바꿔 모든 수업이 자리를 잡았습니다. 아래 변경 기록을 확인한 뒤 신청하세요.";
        }
        // "자리 못 잡은 수업": the lessons to give a time of their own before the request can be sent.
        View UnplacedTray((TimetablePlanSlot[] Lessons, bool Stuck) unplaced, TimetablePosition? showing, ContentPage? from)
        {
            var stack = new VerticalStackLayout { Spacing = 6 };
            if (unplaced.Stuck)
            {
                stack.Add(Text("바꾼 수업끼리 같은 시간에 겹쳤습니다", 13, true));
                var note = Text("한 번 옮긴 수업은 다시 옮기지 않습니다. ‘마지막 변경 되돌리기’로 되돌린 뒤 다른 시간을 고르세요.", 12); note.TextColor = Muted; stack.Add(note);
            }
            else
            {
                var top = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 12 };
                var heading = new VerticalStackLayout { Spacing = 2 };
                heading.Add(Text($"자리 못 잡은 수업 {unplaced.Lessons.Length}개", 13, true));
                var note = Text("방금 바꾼 수업과 같은 시간에 겹친 선생님의 수업입니다. 하나씩 눌러 옮길 시간을 고르세요. 모두 자리를 잡아야 신청할 수 있습니다.", 12); note.TextColor = Muted; heading.Add(note);
                top.Add(heading);
                var auto = DesktopButton("자동으로 정리해 보기", null, true); auto.AutomationId = "mac-board-untangle"; auto.FontSize = 13; auto.VerticalOptions = LayoutOptions.Center;
                ToolTipProperties.SetText(auto, "남은 수업들을 규칙에 맞게 옮기는 방법을 찾아 변경 기록에 더합니다. 마음에 들지 않으면 되돌릴 수 있습니다.");
                auto.Clicked += async (_, _) => await Act(() => AutoUntangle(from));
                top.Add(auto, 1); stack.Add(top);
                var chips = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
                foreach (var lesson in unplaced.Lessons)
                {
                    var here = lesson.Position == showing;
                    var chip = new Button { Text = LessonName(lesson.Position, lesson.Lesson) + (here ? "  · 지금 고르는 중" : "  ›"), IsEnabled = !here, FontSize = 13, Padding = new Thickness(10, 2),
                        Margin = new Thickness(0, 0, 8, 6), BackgroundColor = Colors.Transparent, BorderColor = Line, BorderWidth = 1, CornerRadius = 8, TextColor = Blue, AutomationId = "mac-board-unplaced" };
                    var target = lesson; chip.Clicked += async (_, _) => await Act(async () =>
                    {
                        if (from is not null && Navigation.NavigationStack.LastOrDefault() == from) await Navigation.PopAsync();
                        await Picker(target);
                    });
                    chips.Add(chip);
                }
                stack.Add(chips);
            }
            var tray = DesktopPanel(stack, 12, SwapTangle); tray.Stroke = SwapOverlap;
            return tray;
        }

        // The picked lesson's class over every week it may trade with: green trades at once, orange ones leave a lesson to place.
        async Task Picker(TimetablePlanSlot slot, string? note = null)
        {
            var what = LessonName(slot.Position, slot.Lesson);
            if (PickRefusal(slot, what) is { } refusal) { status.Text = refusal; return; }
            string[] dates; Dictionary<TimetablePosition, TimetableSwapOption> options; TimetableSwapPlan plan;
            if (await LocalEngine(state.Dependencies, state.Exchanges) is { } local)
            {
                dates = EngineDates(local, slot.Position);
                options = local.Options(slot.Position, dates).ToDictionary(o => o.Target);
                plan = new TimetableSwapPlan(local.Data.Revision, local.Slots([slot.Position.ClassId], dates), null, null, local.Data.SwapWeeks);
            }
            else
            {
                dates = PickerDates(slot.Position);
                options = (await source.Send("api/timetable/swap-options", new TimetableSwapOptionsRequest(dates, state.Dependencies, state.Exchanges, slot.Position, true)))
                    .Deserialize(MobileJson.Default.TimetableSwapOptionArray)!.ToDictionary(o => o.Target);
                plan = await PlanOf(dates, [slot.Position.ClassId], state.Exchanges);
            }
            if (!MacScheduleActive(source)) return;
            foreach (var lesson in plan.Slots) state.Known[lesson.Position] = lesson.Lesson;
            var unplaced = await Unplaced();
            var changed = (state.Exchanges ?? []).SelectMany(e => new[] { e.First, e.Second }).ToHashSet();
            var picker = DesktopPage("바꿀 시간 고르기"); var frame = (Grid)picker.Content;
            var stack = new VerticalStackLayout { Padding = new Thickness(24, 16), Spacing = 10 };
            frame.Add(new ScrollView { Content = stack }, 0, 1);
            stack.Add(Text("바꿀 시간 고르기", 22, true));
            var picked = new VerticalStackLayout { Spacing = 2 };
            var label = Text("옮길 수업", 12, true); label.TextColor = Blue; picked.Add(label); picked.Add(Text(what, 15, true));
            var together = options.Values.Select(o => o.Exchanges.Length).DefaultIfEmpty(1).Max();
            if (slot.BundleName is { } bundle) { var b = Text($"묶음수업 ‘{bundle}’" + (together > 1 ? $" · {together}개 반이 함께 옮겨집니다" : " · 묶인 반이 함께 옮겨집니다"), 12); b.TextColor = Muted; picked.Add(b); }
            stack.Add(DesktopPanel(picked, 12, Pale));
            var clean = options.Values.Count(o => !o.Overlap); var tangled = options.Count - clean; var weeks = state.Plan?.SwapWeeks ?? 2;
            var guide = Text(note ?? (options.Count == 0
                ? "바꿀 수 있는 시간이 없습니다. 지난 수업이거나, 수업 불가로 표시된 시간이거나, 묶인 반 선생님들의 시간이 맞지 않습니다. ‘교체 도우미’를 써 보거나 시간표 담당자에게 문의하세요."
                : (clean > 0 ? $"초록 칸 {clean}곳은 누르면 바로 맞바뀝니다." : "바로 바꿀 수 있는 칸은 없습니다.") +
                  (tangled > 0 ? $" 주황 칸 {tangled}곳은 바꾸면 다른 선생님 수업이 같은 시간에 겹쳐, 그 수업의 자리를 한 번 더 정해야 합니다." : "") +
                  (weeks > 0 ? $" {(weeks == 2 ? "다다음 주" : weeks == 1 ? "다음 주" : weeks + "주 뒤")}까지 보여 줍니다." : " 이 학교는 같은 주 안에서만 바꿉니다.")), 13);
            guide.TextColor = Muted; guide.AutomationId = "mac-picker-note"; stack.Add(guide);
            var legend = new HorizontalStackLayout { Spacing = 4 };
            void Key(string text, Color color)
            {
                legend.Add(new Border { WidthRequest = 13, HeightRequest = 13, BackgroundColor = color, Stroke = Line, StrokeThickness = 1, StrokeShape = new RoundRectangle { CornerRadius = 3 }, VerticalOptions = LayoutOptions.Center });
                var t = Text(text, 12); t.TextColor = Muted; t.Margin = new Thickness(0, 0, 10, 0); legend.Add(t);
            }
            Key("옮길 수업", SwapPick); Key("바로 바꿀 수 있음", SwapOption); Key("바꾸면 겹침 생김", SwapTangle); Key("이번 신청으로 바뀐 칸", ChangeTint); Key("교체하지 않는 시간", FixedTint);
            stack.Add(legend);
            var today = DateTime.UtcNow.AddHours(9).Date;
            var lessons = plan.Slots.ToDictionary(s => s.Position);
            var periods = Math.Max(7, plan.Slots.Select(s => s.Position.Period).DefaultIfEmpty(7).Max());
            var cards = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
            foreach (var monday in dates.Select(d => MondayOf(DayOf(d))).Distinct())
            {
                var week = new VerticalStackLayout { Spacing = 6 };
                var ahead = (monday - MondayOf(today)).Days / 7;
                week.Add(Text((ahead switch { 0 => "이번 주", 1 => "다음 주", 2 => "다다음 주", _ => ahead + "주 뒤" }) + $" · {monday:M.d} ~ {monday.AddDays(4):M.d}", 13, true));
                var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
                grid.ColumnDefinitions.Add(new(new GridLength(26))); for (var d = 0; d < 5; d++) grid.ColumnDefinitions.Add(new(new GridLength(78)));
                grid.RowDefinitions.Add(new(GridLength.Auto)); for (var p = 1; p <= periods; p++) grid.RowDefinitions.Add(new(new GridLength(44)));
                for (var d = 0; d < 5; d++)
                {
                    var day = monday.AddDays(d); var head = Text(day.ToString("ddd M.d", KoreanCulture), 12, day == today); head.TextColor = day == today ? Blue : Muted; head.HorizontalTextAlignment = TextAlignment.Center;
                    grid.Add(head, d + 1, 0);
                }
                for (var p = 1; p <= periods; p++)
                {
                    var number = Text(p.ToString(CultureInfo.InvariantCulture), 11); number.TextColor = Faint; number.HorizontalTextAlignment = TextAlignment.Center; number.VerticalTextAlignment = TextAlignment.Center;
                    grid.Add(number, 0, p);
                    for (var d = 0; d < 5; d++)
                    {
                        var at = new TimetablePosition(monday.AddDays(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), slot.Position.ClassId, p);
                        var here = lessons.GetValueOrDefault(at); var option = options.GetValueOrDefault(at); var isPick = at == slot.Position; var past = monday.AddDays(d) < today;
                        var cell = new VerticalStackLayout { Spacing = 0, VerticalOptions = LayoutOptions.Center };
                        var subject = Text(here?.Lesson.Subject is { Length: > 0 } s ? s : past ? "" : "–", 12, true); subject.HorizontalTextAlignment = TextAlignment.Center; subject.LineBreakMode = LineBreakMode.TailTruncation; subject.MaxLines = 1; cell.Add(subject);
                        if (here?.Lesson.TeacherName is { Length: > 0 } teacher) { var who = Text(teacher, 10); who.TextColor = Muted; who.HorizontalTextAlignment = TextAlignment.Center; who.LineBreakMode = LineBreakMode.TailTruncation; cell.Add(who); }
                        var fill = isPick ? SwapPick : option is { Overlap: false } ? SwapOption : option is not null ? SwapTangle : changed.Contains(at) ? ChangeTint : here?.Fixed == true ? FixedTint : Surface;
                        var box = new Border { Content = cell, BackgroundColor = fill, Stroke = isPick ? Blue : option is null ? Line : option.Overlap ? SwapOverlap : Color.FromArgb("#3E9A5C"),
                            StrokeThickness = isPick || option is not null ? 2 : 1, StrokeShape = new RoundRectangle { CornerRadius = 6 }, Padding = new Thickness(3, 2) };
                        if (past || here is null && option is null) box.Opacity = past ? 0.4 : 0.7;
                        var kind = isPick ? "옮길 수업" : option is null ? "" : option.Overlap ? "바꾸면 겹침" : "바꾸기";
                        SemanticProperties.SetDescription(box, $"{BoardDay(at.Date)} {at.Period}교시 {here?.Lesson.Subject} {kind}".Trim());
                        if (here is not null) ToolTipProperties.SetText(box, LessonName(at, here.Lesson) + (option is null ? "" : option.Overlap ? "\n바꾸면 다른 선생님 수업이 같은 시간에 겹칩니다. 바꾼 뒤 그 수업의 자리를 한 번 더 정합니다." : "\n누르면 맞바꿉니다."));
                        if (option is not null)
                        {
                            box.AutomationId = "mac-picker-option";
                            var chosen = option; var tap = new TapGestureRecognizer(); tap.Tapped += async (_, _) => await Act(() => Apply(chosen, picker)); box.GestureRecognizers.Add(tap);
                        }
                        grid.Add(box, d + 1, p);
                    }
                }
                week.Add(grid);
                cards.Add(DesktopPanel(week, 12));
                ((View)cards.Children.Last()).Margin = new Thickness(0, 0, 12, 12);
            }
            stack.Add(cards);
            if (unplaced.Lessons.Length > 0 || unplaced.Stuck) stack.Add(UnplacedTray(unplaced, slot.Position, picker));
            if (state.Moves.Count > 0)
            {
                var edits = new HorizontalStackLayout { Spacing = 8, HorizontalOptions = LayoutOptions.End };
                Button Edit(string text, Action change)
                {
                    var button = new Button { Text = text, FontSize = 13, BackgroundColor = Colors.Transparent, BorderWidth = 0, TextColor = Blue, Padding = new Thickness(8, 2) };
                    button.Clicked += async (_, _) => await Act(async () => { change(); state.RequestId = null; if (Navigation.NavigationStack.LastOrDefault() == picker) await Navigation.PopAsync(); await Load(); });
                    return button;
                }
                edits.Add(Edit("마지막 변경 되돌리기", () => state.Moves.RemoveAt(state.Moves.Count - 1))); edits.Add(Edit("처음으로", state.Moves.Clear));
                stack.Add(edits);
            }
            await Navigation.PushAsync(picker);
        }
        // Marks or unmarks one period as impossible to teach: the signed-in teacher's own, or any teacher's for the timetable manager.
        async Task Mark(string day, int period, string teacherKey, string teacherName, bool own)
        {
            var today = DateTime.UtcNow.AddHours(9).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (string.CompareOrdinal(day, today) < 0) { status.Text = "지난 날짜는 바꿀 수 없습니다."; return; }
            // Teachers known only by the name in the NEIS file have no account to keep the marks with.
            if (teacherKey.StartsWith("name:", StringComparison.Ordinal)) { status.Text = $"{teacherName} 선생님은 교무톡 계정과 연결되지 않아 수업 불가 시간을 표시할 수 없습니다."; return; }
            var open = state.Dates.Where(d => string.CompareOrdinal(d, today) >= 0).ToArray();
            var times = (state.Plan!.Unavailable ?? []).Where(u => u.TeacherId == teacherKey && open.Contains(u.Date)).Select(u => new TimetableTime(u.Date, u.Period)).ToList();
            var had = times.RemoveAll(t => t.Date == day && t.Period == period) > 0;
            if (!had) times.Add(new(day, period));
            await source.Send("api/timetable/unavailable", new TimetableUnavailableUpdate(open, times.ToArray(), own ? null : teacherKey), method: HttpMethod.Put);
            await Load();
            var who = own ? "" : teacherName + " 선생님의 ";
            status.Text = had ? $"{who}{BoardDay(day)} {period}교시 수업 불가 표시를 지웠습니다." : $"{who}{BoardDay(day)} {period}교시를 수업 불가로 표시했습니다. 다른 선생님이 교체할 때 이 시간에는 {(own ? "선생님" : "그 선생님")} 수업이 들어오지 않습니다.";
        }
        void Pressed(TimetablePlanSlot[] lessons)
        {
            if (state.Busy) return;
            if (state.Pick is not null && lessons.Select(l => l.Position).FirstOrDefault(state.Options.ContainsKey) is { } target)
            { var option = state.Options[target]; _ = Act(() => Apply(option)); return; }
            // Picking anything on this week's board lets go of a lesson carried from another week.
            if (state.Carry is not null) { state.Carry = null; if (state.CarryChip is { } chip) chip.IsVisible = false; }
            if (lessons.Length == 0) { ClearPick(); status.Text = ""; return; }
            var slot = lessons.FirstOrDefault(l => l.Mine) ?? lessons[0];
            // A tap on a lesson lights this week's trades on the board and opens 바꿀 시간 고르기 for every week it may trade with.
            _ = Act(async () => { if (state.Pick?.Position != slot.Position) await PickLesson(slot); if (state.Pick?.Position == slot.Position) await Picker(slot); });
        }

        // 교체 도우미: the teacher says which periods to empty, theirs and any colleagues' (a trip together); the Mac finds whole
        // requests that keep every rule, on the same day first and further only when the teacher presses for it (7, then 14 days
        // either side), the fewest lessons of other teachers moved first. With a wish and AI allowed, the AI puts those requests in the order that suits it. The chosen one
        // lands on the board as ordinary changes, to be checked and sent as usual.
        async Task Helper()
        {
            var today = DateTime.UtcNow.AddHours(9).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var first = state.Dates.FirstOrDefault(d => string.CompareOrdinal(d, today) >= 0) ?? state.Dates[0];
            var help = DesktopPage("교체 도우미"); var frame = (Grid)help.Content;
            var stack = new VerticalStackLayout { Padding = new Thickness(28, 18), Spacing = 10, MaximumWidthRequest = 760 }; frame.Add(new ScrollView { Content = stack }, 0, 1);
            stack.Add(Text("교체 도우미", 22, true));
            var intro = Text("비울 시간을 고르면 겹침·수업 불가 시간·지난 수업을 지키는 교체안을 찾습니다. 같은 날 안에서 먼저 찾고, 없으면 앞뒤 7일, 14일로 넓힐 수 있습니다.", 13); intro.TextColor = Muted; stack.Add(intro);
            var form = new VerticalStackLayout { Spacing = 8 };
            form.Add(Text("비울 날짜와 교시", 13, true));
            var date = new DatePicker { ClassId = "school-field", Format = "yyyy.MM.dd", Date = DateTime.ParseExact(first, "yyyy-MM-dd", CultureInfo.InvariantCulture), VerticalOptions = LayoutOptions.Center, AutomationId = "mac-helper-date" };
            var periods = Enumerable.Range(1, 7).Select(n => new CheckBox { Color = Blue, VerticalOptions = LayoutOptions.Center, AutomationId = "mac-helper-period-" + n }).ToArray();
            var row = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, AlignItems = Microsoft.Maui.Layouts.FlexAlignItems.Center };
            row.Add(new Border { Content = date, Margin = new Thickness(0, 0, 12, 0), StrokeThickness = 0 });
            for (var i = 0; i < periods.Length; i++) row.Add(new HorizontalStackLayout { Spacing = 2, Margin = new Thickness(0, 0, 10, 0), Children = { periods[i], Mid(Text((i + 1) + "교시", 13)) } });
            form.Add(row);
            // Folded away until asked for: most teachers empty only their own lessons.
            var alsoBox = new CheckBox { Color = Blue, VerticalOptions = LayoutOptions.Center, AutomationId = "mac-helper-also" };
            form.Add(new HorizontalStackLayout { Spacing = 4, Children = { alsoBox, Mid(Text("다른 선생님 수업도 함께 비우기 (함께 출장 등)", 13)) } });
            var others = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, Margin = new Thickness(24, 0, 0, 0), IsVisible = false }; form.Add(others);
            var chosenOthers = new HashSet<string>(); SwapEngine? helperEngine = null;
            async Task ListOthers()
            {
                var hours = periods.Select((box, i) => (box, i)).Where(x => x.box.IsChecked).Select(x => x.i + 1).ToHashSet();
                others.Clear(); others.IsVisible = alsoBox.IsChecked;
                if (!others.IsVisible) return;
                Label Quiet(string text) { var label = Text(text, 12); label.TextColor = Faint; return label; }
                if (hours.Count == 0 || date.Date is not { } on) { others.Add(Quiet("비울 교시를 먼저 고르세요.")); return; }
                try { helperEngine ??= await LocalEngine([], null); }
                catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException) { others.Add(Quiet(error.Message)); return; }
                if (helperEngine is null) { others.Add(Quiet("학교 서버를 업데이트하면 다른 선생님 수업도 함께 비울 수 있습니다.")); return; }
                var day = on.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var teachers = helperEngine.Lessons.Where(l => l.Key.Date == day && hours.Contains(l.Key.Period) && !helperEngine.Owns(l.Value) && !helperEngine.IsFixed(l.Key))
                    .GroupBy(l => helperEngine.TeacherOf(l.Value)).OrderBy(g => g.First().Value.TeacherName, StringComparer.Create(KoreanCulture, false)).ToArray();
                if (teachers.Length == 0) { others.Add(Quiet("고른 시간에 수업이 있는 다른 선생님이 없습니다.")); return; }
                foreach (var teacher in teachers)
                {
                    var box = new CheckBox { Color = Blue, IsChecked = chosenOthers.Contains(teacher.Key), VerticalOptions = LayoutOptions.Center };
                    box.CheckedChanged += (_, e) => { if (e.Value) chosenOthers.Add(teacher.Key); else chosenOthers.Remove(teacher.Key); };
                    others.Add(new HorizontalStackLayout { Spacing = 2, Margin = new Thickness(0, 0, 14, 0), Children = { box, Mid(Text($"{teacher.First().Value.TeacherName} ({string.Join(",", teacher.Select(l => l.Key.Period).Distinct().Order())}교시)", 13)) } });
                }
            }
            alsoBox.CheckedChanged += async (_, _) => await ListOthers();
            date.DateSelected += async (_, _) => await ListOthers();
            foreach (var box in periods) box.CheckedChanged += async (_, _) => await ListOthers();
            var wish = new Editor { Placeholder = "예: 오후 수업과는 바꾸지 말아 주세요. 3학년 수업은 피해 주세요.", MaxLength = 300, HeightRequest = 64, FontSize = 14, BackgroundColor = Colors.Transparent, AutoSize = EditorAutoSizeOption.Disabled };
            if (MacFeature("ai"))
            {
                form.Add(Text("AI에게 전할 말 (선택)", 13, true)); form.Add(DesktopPanel(wish, 6));
                var aiNote = Text("적으면 AI가 찾은 교체안 중 맞는 순서를 고릅니다. 요청 글과 요일·교시·학급·과목만 보내고 선생님 이름은 기호로 바꿉니다.", 11); aiNote.TextColor = Faint; form.Add(aiNote);
            }
            var mark = new CheckBox { IsChecked = true, Color = Blue, VerticalOptions = LayoutOptions.Center };
            form.Add(new HorizontalStackLayout { Spacing = 4, Children = { mark, Mid(Text("비운 시간을 내 ‘수업 불가’ 시간으로 함께 표시", 13)) } });
            var find = DesktopButton("교체안 찾기", null, true); find.AutomationId = "mac-helper-find"; find.HorizontalOptions = LayoutOptions.End; form.Add(find);
            stack.Add(DesktopPanel(form, 16));
            var note = Text("", 12); note.TextColor = Muted; note.AutomationId = "mac-helper-note"; stack.Add(note);
            var results = new VerticalStackLayout { Spacing = 8 }; stack.Add(results);
            var asked = "";
            async Task Press(int reach) { try { await Find(reach); } catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException) { note.Text = error.Message; } }
            async Task Find(int reach = 0)
            {
                results.Clear(); note.Text = "";
                if (date.Date is not { } chosen) throw new InvalidOperationException("비울 날짜를 고르세요.");
                var hours = periods.Select((box, i) => (box, i)).Where(x => x.box.IsChecked).Select(x => x.i + 1).ToArray();
                if (hours.Length == 0) throw new InvalidOperationException("비울 교시를 하나 이상 고르세요.");
                var day = chosen.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var monday = chosen.Date.AddDays(-(((int)chosen.DayOfWeek + 6) % 7));
                var dates = Enumerable.Range(0, 5).Select(i => monday.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
                if (!dates.Contains(day)) throw new InvalidOperationException("월요일부터 금요일 사이의 수업일을 고르세요.");
                var vacate = hours.Select(h => new TimetableTime(day, h)).ToArray();
                var what = BoardDay(day) + " " + string.Join(", ", hours.Select(h => h + "교시"));
                var hourSet = hours.ToHashSet();
                // Only teachers who still teach then: a period unticked since takes theirs away.
                var also = helperEngine is null || !alsoBox.IsChecked ? [] : chosenOthers.Where(key => helperEngine.Lessons.Any(l => l.Key.Date == day && hourSet.Contains(l.Key.Period) && helperEngine.TeacherOf(l.Value) == key)).ToArray();
                // A wider look belongs to the question it was offered for: changed since, it starts on the same day again.
                var question = day + "|" + string.Join(",", hours) + "|" + string.Join(",", also.Order(StringComparer.Ordinal));
                if (question != asked) reach = 0;
                asked = question;
                TimetablePosition[] vacated = []; var alsoNames = ""; var counted = false; var complete = true;
                int? wider = null; string[] widerDates = []; var narrowed = false;
                find.IsEnabled = false; find.Text = $"찾는 중… (최대 {SwapEngine.DefaultBudgetMs / 1000}초)";
                try
                {
                    TimetableSuggestion[] found; Dictionary<TimetablePosition, TimetableSlot> lessons; TimetableUnavailable[] marked;
                    // The search runs on this Mac with the lessons the server sent; an older server still answers it itself.
                    if (await LocalEngine([], null) is { } local)
                    {
                        if (!local.Data.Dates.Contains(day)) throw new InvalidOperationException("교체 도우미는 이번 주부터 2주 뒤까지의 수업일에 씁니다.");
                        var theirs = local.Lessons.Where(l => l.Key.Date == day && hourSet.Contains(l.Key.Period) && also.Contains(local.TeacherOf(l.Value))).ToArray();
                        vacated = theirs.Select(l => l.Key).ToArray();
                        alsoNames = string.Join(", ", theirs.GroupBy(l => local.TeacherOf(l.Value)).Select(g => $"{g.First().Value.TeacherName} {string.Join(",", g.Select(l => l.Key.Period).Distinct().Order())}교시"));
                        var result = await Task.Run(() => local.Suggest(vacate, also: also, days: reach)); counted = true; complete = result.Complete;
                        if (result.Problem is { } problem) throw new InvalidOperationException(problem);
                        found = result.Plans; lessons = local.Lessons.ToDictionary(l => l.Key, l => l.Value); marked = local.Data.Unavailable;
                        wider = local.WiderReach(day, reach); if (wider is { } further) widerDates = local.Reach(day, further);
                        narrowed = local.Data.SwapWeeks < 2;
                    }
                    else
                    {
                        if (also.Length > 0) throw new InvalidOperationException("학교 서버를 업데이트하면 다른 선생님 수업도 함께 비울 수 있습니다.");
                        found = (await source.Send("api/timetable/swap-suggestions", new TimetableSuggestionRequest(dates, [], null, vacate))).Deserialize(MobileJson.Default.TimetableSuggestionArray)!;
                        var plan = (await source.Send("api/timetable/swap-plan", new TimetableSwapPlanRequest(dates, [], null))).Deserialize(MobileJson.Default.TimetableSwapPlan)!;
                        lessons = plan.Slots.ToDictionary(s => s.Position, s => s.Lesson); marked = plan.Unavailable ?? [];
                    }
                    if (found.Length == 0)
                    {
                        var where = counted ? SwapEngine.ReachName(reach) + (reach == 0 ? " " : " 안의 ") : "";
                        var said0 = what + SchoolMessenger.Desktop.Josa.Eul(what) + (complete ? $" 비우는 {where}교체안이 없습니다." : $" 비우는 {where}교체안을 {SwapEngine.DefaultBudgetMs / 1000}초 안에 찾지 못했습니다.");
                        if (wider is not { } widerReach)
                        {
                            note.Text = said0 + (narrowed ? " 학교에서 정한 교체 범위 안에서는 더 넓힐 날짜가 없습니다." : "") + " 교시를 줄이거나, 표에서 직접 옮기거나, 관련 선생님과 상의해 보세요.";
                            return;
                        }
                        // Nothing this near: say so and let the teacher decide to look further.
                        var offer = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 12 };
                        var span = Text($"{BoardDay(widerDates[0])} ~ {BoardDay(widerDates[^1])} 수업과 바꾸는 방법을 찾습니다.", 12); span.TextColor = Muted;
                        offer.Add(new VerticalStackLayout { Spacing = 4, VerticalOptions = LayoutOptions.Center, Children = { Text($"{SwapEngine.ReachName(widerReach)}로 넓혀 찾을까요?", 13, true), span } });
                        var widen = DesktopButton(SwapEngine.ReachName(widerReach) + "에서 찾기", null, true); widen.FontSize = 13; widen.VerticalOptions = LayoutOptions.Center; widen.AutomationId = "mac-helper-widen"; offer.Add(widen, 1);
                        widen.Clicked += async (_, _) => await Press(widerReach);
                        results.Add(DesktopPanel(offer, 14)); note.Text = said0;
                        return;
                    }
                    // Ideas may reach into the weeks lessons trade across; their lessons are read a week at a time.
                    foreach (var week in found.SelectMany(f => f.Exchanges).SelectMany(e => new[] { e.First.Date, e.Second.Date }).Where(d => !dates.Contains(d))
                        .Select(d => { var t = DateTime.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture); return t.AddDays(-(((int)t.DayOfWeek + 6) % 7)); }).Distinct())
                        foreach (var slot in (await source.Send("api/timetable/swap-plan", new TimetableSwapPlanRequest(Enumerable.Range(0, 5).Select(i => week.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray(), [], null))).Deserialize(MobileJson.Default.TimetableSwapPlan)!.Slots)
                            lessons[slot.Position] = slot.Lesson;
                    bool Away(TimetableSuggestion idea) => idea.Exchanges.Any(e => !dates.Contains(e.First.Date) || !dates.Contains(e.Second.Date));
                    string Lesson(TimetablePosition p, Func<string, string> name) => lessons.TryGetValue(p, out var l) ? $"{p.Period}교시 {l.Subject}({name(l.TeacherName)})" : p.Period + "교시";
                    string Line(TimetableExchange e, Func<string, string> name) => $"{BoardDay(e.First.Date)} {(lessons.TryGetValue(e.First, out var l) ? BoardClass(l.ClassName) : "")} {Lesson(e.First, name)}  ↔  " +
                        (e.Second.Date == e.First.Date ? "" : BoardDay(e.Second.Date) + " ") + Lesson(e.Second, name);
                    var order = Enumerable.Range(0, found.Length).ToArray(); string? said = null;
                    if (MacFeature("ai") && (wish.Text ?? "").Trim().Length > 0)
                    {
                        await MacAi.Load();
                        if (!MacAi.Ready) note.Text = "AI가 연결되지 않아 프로그램이 찾은 순서로 보여 줍니다. 내 정보 → AI 연결에서 연결할 수 있습니다.";
                        else
                        {
                            var names = new SchoolMessenger.Desktop.SwapAdvice.Names(source.Session.GetProperty("user").GetProperty("name").GetString() ?? "");
                            var prompt = SchoolMessenger.Desktop.SwapAdvice.Prompt(wish.Text ?? "", what, found.Select(f => (f.SameDay, f.Exchanges.Select(e => Line(e, names.Of)).ToArray())).ToArray());
                            find.Text = "AI가 고르는 중…";
                            try { (order, said) = SchoolMessenger.Desktop.SwapAdvice.Read(await MacAi.Ask(SchoolMessenger.Desktop.SwapAdvice.Instructions, prompt, CancellationToken.None), found.Length); }
                            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidOperationException or IOException or JsonException)
                            { note.Text = "AI 응답을 받지 못해 프로그램이 찾은 순서로 보여 줍니다. " + error.Message; }
                        }
                    }
                    if (said is { Length: > 0 })
                    {
                        var advice = new VerticalStackLayout { Spacing = 4 };
                        var by = Text(MacAi.Name(MacAi.InUse ?? MacAi.ChatGpt) + "의 의견 · 교체안은 모두 프로그램이 규칙을 확인한 것입니다", 11); by.TextColor = Faint; advice.Add(by);
                        advice.Add(Text(said, 13)); results.Add(DesktopPanel(advice, 12, Subtle));
                    }
                    for (var rank = 0; rank < order.Length; rank++)
                    {
                        var idea = found[order[rank]]; var lines = idea.Exchanges.Select(e => Line(e, n => n)).ToArray();
                        var card = new VerticalStackLayout { Spacing = 4 };
                        var top = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) } };
                        var moved = !counted ? "" : idea.MovedLessons == 0 ? " · 다른 선생님 수업은 그대로" : $" · 다른 선생님 수업 {idea.MovedLessons}개({idea.MovedTeachers}명)";
                        var heading = Text($"교체안 {rank + 1} · {(idea.SameDay ? "같은 날" : Away(idea) ? "다른 주 포함" : "다른 날 포함")} · {idea.Exchanges.Length}쌍{moved}", 13, true); heading.VerticalOptions = LayoutOptions.Center; top.Add(heading);
                        var use = DesktopButton("이 안으로 바꾸기", null, rank == 0); use.FontSize = 13; use.MinimumHeightRequest = 30; use.Padding = new Thickness(12, 2); use.AutomationId = "mac-helper-use"; top.Add(use, 1);
                        card.Add(top);
                        foreach (var line in lines) { var t = Text(line, 12); t.TextColor = Muted; card.Add(t); }
                        results.Add(DesktopPanel(card, 12));
                        use.Clicked += async (_, _) =>
                        {
                            try
                            {
                                if (mark.IsChecked)
                                {
                                    var me = source.Session.GetProperty("user").GetProperty("id").GetString()!;
                                    var open = dates.Where(d => string.CompareOrdinal(d, today) >= 0).ToArray();
                                    var times = marked.Where(u => u.TeacherId == me && open.Contains(u.Date)).Select(u => new TimetableTime(u.Date, u.Period)).Concat(vacate).Distinct().ToArray();
                                    await source.Send("api/timetable/unavailable", new TimetableUnavailableUpdate(open, times), method: HttpMethod.Put);
                                }
                                var replaced = state.Moves.Count;
                                state.Week = monday; state.Moves.Clear(); state.Assume = false; state.RequestId = null;
                                state.Moves.Add((new TimetableSwapOption(idea.Exchanges[0].Second, idea.Exchanges), string.Join("\n", lines)));
                                state.Vacated = vacated.Length > 0 ? vacated : null;
                                if (state.Reason.Length == 0) state.Reason = what + " 비움" + (alsoNames.Length > 0 ? " · 함께 비움: " + alsoNames : "") + " (교체 도우미)";
                                if (Navigation.NavigationStack.LastOrDefault() == help) await Navigation.PopAsync();
                                await Act(Load);
                                status.Text = "교체안을 표에 반영했습니다. 바뀐 칸을 확인하고 ‘교체 신청 제출’을 누르세요." + (replaced > 0 ? " 표에서 바꾸던 내용은 지웠습니다." : "") + (Away(idea) ? " 다른 주 칸은 ‘›’로 넘겨 확인하세요." : "");
                            }
                            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException) { note.Text = error.Message; }
                        };
                    }
                    if (note.Text.Length == 0) note.Text = $"{what}{SchoolMessenger.Desktop.Josa.Eul(what)} 비우는 {(counted ? SwapEngine.ReachName(reach) + (reach == 0 ? " " : " 안의 ") : "")}교체안 {found.Length}개를 찾았습니다." + (said is { Length: > 0 } ? " AI가 요청에 맞게 순서를 정했습니다." : !counted ? " 같은 날 교체를 먼저 보여 줍니다." : complete ? " 다른 선생님 수업을 가장 적게 옮기는 안부터 보여 줍니다."
                        : $" 경우가 많아 {SwapEngine.DefaultBudgetMs / 1000}초 안에 다 살펴보지는 못했습니다. 찾은 것 중 다른 선생님 수업을 가장 적게 옮기는 안부터 보여 줍니다.");
                }
                finally { find.IsEnabled = true; find.Text = "교체안 찾기"; }
            }
            find.Clicked += async (_, _) => await Press(0);
            await Navigation.PushAsync(help);
        }

        View Arrange(TimetableSwap[] pending, (TimetablePlanSlot[] Lessons, bool Stuck) unplaced)
        {
            var plan = state.Plan!;
            var root = new Grid { RowDefinitions = { new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) }, RowSpacing = 6 };
            // Title row: week, then the two switches.
            var head = new HorizontalStackLayout { Spacing = 6 };
            Button Step(string label, int days, string name)
            {
                var button = new Button { Text = label, FontSize = 18, WidthRequest = 34, MinimumHeightRequest = 30, Padding = 0, BackgroundColor = Colors.Transparent, BorderWidth = 0, TextColor = Blue };
                SemanticProperties.SetDescription(button, name); ToolTipProperties.SetText(button, name);
                button.Clicked += async (_, _) => await Act(async () => { state.Carry = state.Pick ?? state.Carry; state.Week = state.Week.AddDays(days); await Load(); });
                return button;
            }
            var week = Text(state.Week.ToString("M.d", CultureInfo.InvariantCulture) + " ~ " + state.Week.AddDays(4).ToString("M.d", CultureInfo.InvariantCulture), 14, true); week.VerticalOptions = LayoutOptions.Center;
            head.Add(Step("‹", -7, "이전 주")); head.Add(week); head.Add(Step("›", 7, "다음 주"));
            View Toggle(string label, bool value, Action<bool> change, string id)
            {
                var row = new HorizontalStackLayout { Spacing = 2, Margin = new Thickness(12, 0, 0, 0) };
                var box = new CheckBox { IsChecked = value, Color = Blue, AutomationId = id, VerticalOptions = LayoutOptions.Center };
                var text = Text(label, 13); text.VerticalOptions = LayoutOptions.Center;
                box.CheckedChanged += async (_, e) => await Act(async () => { change(e.Value); await Load(); });
                row.Add(box); row.Add(text); return row;
            }
            var mine = plan.Slots.Where(s => s.Mine).ToArray();
            if (mine.Length > 0) head.Add(Toggle("모든 선생님 보기", state.All, v => state.All = v, "mac-board-all"));
            if (pending.Length > 0 && state.Moves.Count == 0) head.Add(Toggle($"대기 중인 신청 {pending.Length}건을 승인된 것으로 보기", state.Assume, v => state.Assume = v, "mac-board-assume"));
            // A server older than these features sends no marks: the two tools then stay hidden.
            if (plan.Unavailable is not null && (mine.Length > 0 || state.Manager))
            {
                // The timetable manager marks for every teacher; anyone else marks their own row.
                var whose = state.Manager ? "선생님 줄에서(시간표 담당자는 모든 선생님 줄)" : "내 줄에서(다른 선생님 줄은 흐려지고 눌리지 않습니다)";
                head.Add(Toggle("수업 불가 시간 고르기", state.Marking, v => { state.Marking = v; status.Text = v ? whose + " 수업할 수 없는 칸을 누르세요. 다시 누르면 지워집니다. 다른 선생님이 교체할 때 이 시간에는 그 선생님 수업이 들어오지 않습니다." : ""; }, "mac-board-marking"));
            }
            if (plan.Unavailable is not null && mine.Length > 0)
            {
                var helper = DesktopButton("교체 도우미", null, true); helper.AutomationId = "mac-board-helper"; helper.FontSize = 14; helper.MinimumHeightRequest = 32; helper.Padding = new Thickness(12, 2); helper.Margin = new Thickness(12, 0, 0, 0);
                ToolTipProperties.SetText(helper, "비울 시간을 알려 주면 규칙에 맞는 교체안을 찾아 줍니다.");
                helper.Clicked += async (_, _) => await Act(Helper); head.Add(helper);
            }
            state.CarryChip = null;
            if (state.Carry is { } carried && !state.Dates.Contains(carried.Position.Date))
            {
                var chip = new Button { Text = $"옮길 수업 · {BoardDay(carried.Position.Date)} {BoardClass(carried.Lesson.ClassName)} {carried.Position.Period}교시 {carried.Lesson.Subject}   ✕", AutomationId = "mac-board-carry",
                    FontSize = 13, MinimumHeightRequest = 30, Padding = new Thickness(10, 2), Margin = new Thickness(12, 0, 0, 0), BackgroundColor = Colors.Transparent, BorderWidth = 0, TextColor = Blue };
                ToolTipProperties.SetText(chip, "다른 주에서 고른 수업입니다. 누르면 고른 수업을 놓습니다.");
                chip.Clicked += (_, _) => { state.Carry = null; ClearPick(); chip.IsVisible = false; status.Text = ""; };
                head.Add(chip); state.CarryChip = chip;
            }
            root.Add(head, 0, 0);

            // How to use it, or what just happened, and the colour key on the right.
            var under = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 12 };
            if (status.Text.Length == 0) status.Text = "옮길 수업을 누르면 ‘바꿀 시간 고르기’가 열려 " +
                (plan.SwapWeeks is > 0 ? "이번 주부터 " + (plan.SwapWeeks == 1 ? "다음 주" : plan.SwapWeeks == 2 ? "다다음 주" : plan.SwapWeeks + "주 뒤") + "까지" : "이번 주 안에서") + " 바꿀 수 있는 시간이 초록색으로 보입니다.";
            (status.Parent as Layout)?.Remove(status); under.Add(status);
            var legend = new HorizontalStackLayout { Spacing = 4, VerticalOptions = LayoutOptions.Start };
            void Key(string label, Color color)
            {
                legend.Add(new Border { WidthRequest = 13, HeightRequest = 13, BackgroundColor = color, Stroke = Line, StrokeThickness = 1, StrokeShape = new RoundRectangle { CornerRadius = 3 }, VerticalOptions = LayoutOptions.Center });
                var text = Text(label, 12); text.TextColor = Muted; text.Margin = new Thickness(0, 0, 8, 0); legend.Add(text);
            }
            Key("내 수업", Pale); Key("바꿀 수 있는 수업", SwapOption); Key("이번 신청으로 바뀐 칸", ChangeTint);
            // Shown only while the request has one, so the key still fits a small window.
            if (plan.Overlaps is { Length: > 0 }) { Key("겹친 수업", SwapOverlap); Key("바꾸면 겹침", SwapTangle); }
            if (plan.Slots.Any(s => s.Fixed)) Key("교체하지 않는 시간", FixedTint);
            var bundleKey = Text("◆ 묶음수업 · 같은 색은 같은 묶음", 12); bundleKey.TextColor = Muted; legend.Add(bundleKey);
            if (plan.Unavailable is { Length: > 0 }) { var markKey = Text("   ⊘·불가 수업 불가 표시", 12); markKey.TextColor = Muted; legend.Add(markKey); }
            under.Add(legend, 1);
            root.Add(under, 0, 1);

            root.Add(BoardTable(pending), 0, 2);
            var bottom = new VerticalStackLayout { Spacing = 8 };
            if (unplaced.Lessons.Length > 0 || unplaced.Stuck) bottom.Add(UnplacedTray(unplaced, null, null));
            bottom.Add(Record());
            root.Add(bottom, 0, 3);
            return root;
        }

        View BoardTable(TimetableSwap[] pending)
        {
            var plan = state.Plan!; var dates = state.Dates; var today = DateTime.UtcNow.AddHours(9).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (plan.Slots.Length == 0) return DesktopEmptyState("이 주에는 시간표가 없습니다", "다른 주로 이동하거나 기초시간표가 등록되었는지 확인하세요.");
            var periods = Math.Max(7, plan.Slots.Max(s => s.Position.Period));
            var mine = plan.Slots.Where(s => s.Mine).ToArray();
            var myRooms = mine.Select(s => s.Position.ClassId).ToHashSet();
            var changed = (state.Exchanges ?? []).SelectMany(e => new[] { e.First, e.Second }).ToHashSet();
            var overlaps = (plan.Overlaps ?? []).ToHashSet();
            var marks = (plan.Unavailable ?? []).Select(u => (u.TeacherId, u.Date, u.Period)).ToHashSet();
            var waiting = pending.SelectMany(s => s.Changes.Select(c => c.Position)).ToHashSet();
            // A trade partner teaches one of my classes, so those teachers come first; "everyone" shows the whole school.
            var rows = plan.Slots.Where(s => state.All || mine.Length == 0 || s.Mine || myRooms.Contains(s.Position.ClassId))
                .GroupBy(s => BoardTeacher(s.Lesson)).Select(g => (Key: g.Key, Name: g.First().Lesson.TeacherName, Mine: g.Any(s => s.Mine)))
                .OrderByDescending(t => t.Mine).ThenBy(t => t.Name, StringComparer.Create(KoreanCulture, false)).ToArray();
            var byTeacher = plan.Slots.ToLookup(s => (BoardTeacher(s.Lesson), s.Position.Date, s.Position.Period));
            const double nameWidth = 72;
            Grid Columns() { var g = new Grid { ColumnSpacing = 1, RowSpacing = 1, BackgroundColor = Line }; g.ColumnDefinitions.Add(new(new GridLength(nameWidth))); for (var i = 0; i < dates.Length * periods; i++) g.ColumnDefinitions.Add(new(GridLength.Star)); return g; }
            Label Cell(string text, Color back, Color ink, double size = 11, bool bold = false) =>
                new() { Text = text, BackgroundColor = back, TextColor = ink, FontSize = size, FontAttributes = bold ? FontAttributes.Bold : FontAttributes.None, HorizontalTextAlignment = TextAlignment.Center, VerticalTextAlignment = TextAlignment.Center, LineBreakMode = LineBreakMode.TailTruncation, MaxLines = 1 };
            var header = Columns(); header.RowDefinitions.Add(new(new GridLength(26))); header.RowDefinitions.Add(new(new GridLength(20)));
            var corner = Cell("교사", Subtle, Muted, 12); header.Add(corner, 0, 0); Microsoft.Maui.Controls.Grid.SetRowSpan(corner, 2);
            for (var d = 0; d < dates.Length; d++)
            {
                var isToday = dates[d] == today;
                var day = Cell(BoardDay(dates[d]) + (isToday ? " · 오늘" : ""), Subtle, isToday ? Blue : Navy, 12, true);
                header.Add(day, 1 + d * periods, 0); Microsoft.Maui.Controls.Grid.SetColumnSpan(day, periods);
                for (var p = 1; p <= periods; p++) header.Add(Cell(p.ToString(CultureInfo.InvariantCulture), Subtle, Muted, 10), d * periods + p, 1);
            }
            var body = Columns();
            for (var r = 0; r < rows.Length; r++)
            {
                body.RowDefinitions.Add(new(new GridLength(24)));
                var teacher = rows[r];
                // While marking, a teacher who is not the timetable manager can touch only their own row: the others fade and do not respond.
                var locked = state.Marking && !teacher.Mine && !state.Manager;
                var name = Cell(teacher.Name, teacher.Mine ? Pale : Subtle, teacher.Mine ? Blue : Navy, 12, teacher.Mine); name.HorizontalTextAlignment = TextAlignment.Start; name.Padding = new Thickness(8, 0, 4, 0);
                if (locked) name.Opacity = 0.4;
                ToolTipProperties.SetText(name, teacher.Name); body.Add(name, 0, r);
                for (var d = 0; d < dates.Length; d++)
                    for (var p = 1; p <= periods; p++)
                    {
                        var lessons = byTeacher[(teacher.Key, dates[d], p)].ToArray();
                        var day = dates[d]; var period = p;
                        var marked = marks.Contains((teacher.Key, day, period));
                        var cell = Cell("", Surface, Navy, 10.5);
                        if (marked && lessons.Length == 0)
                        {
                            cell.Text = "불가"; cell.TextColor = Faint; state.Paint[cell] = ("blocked", null); Repaint(cell);
                            ToolTipProperties.SetText(cell, $"{teacher.Name} 선생님이 수업할 수 없다고 표시한 시간");
                            SemanticProperties.SetDescription(cell, $"{teacher.Name} {BoardDay(day)} {period}교시 수업 불가"); cell.AutomationId = "mac-board-blocked";
                        }
                        if (lessons.Length > 0)
                        {
                            var first = lessons[0];
                            cell.Text = (marked ? "⊘" : "") + BoardClass(first.Lesson.ClassName) + (lessons.Length > 1 ? "+" + (lessons.Length - 1) : "") + (first.BundleName is null ? "" : "◆");
                            cell.TextColor = first.Mine ? Blue : Navy; cell.FontAttributes = FontAttributes.Bold;
                            var bundle = lessons.FirstOrDefault(l => l.BundleName is not null)?.BundleName is { } b && state.Bundles.TryGetValue(b, out var tint) ? tint : (Color?)null;
                            state.Paint[cell] = (lessons.Any(l => overlaps.Contains(l.Position)) ? "overlap" : lessons.Any(l => changed.Contains(l.Position)) ? "changed" : first.Fixed ? "fixed" : first.Mine ? "mine" : "lesson", bundle);
                            Repaint(cell);
                            var tip = string.Join("\n", lessons.Select(l => $"{l.Lesson.ClassName} {l.Position.Period}교시 · {l.Lesson.Subject} ({l.Lesson.TeacherName})" +
                                (l.BundleName is null ? "" : " · 묶음 " + l.BundleName) + (changed.Contains(l.Position) ? " · 이번 신청으로 바뀜" : "") + (waiting.Contains(l.Position) ? " · 대기 중인 신청 있음" : "") + (overlaps.Contains(l.Position) ? " · 같은 시간에 수업이 겹침" : ""))) +
                                (marked ? "\n이 시간은 수업할 수 없다고 표시함" : "") + (first.Fixed ? "\n교체하지 않는 시간 · 시간표 담당자만 바꿀 수 있습니다" : "");
                            ToolTipProperties.SetText(cell, tip); SemanticProperties.SetDescription(cell, $"{teacher.Name} {BoardDay(dates[d])} {p}교시 {first.Lesson.ClassName} {first.Lesson.Subject}");
                            cell.AutomationId = "mac-board-cell";
                            if (string.CompareOrdinal(dates[d], today) < 0) cell.Opacity = 0.45;
                            foreach (var lesson in lessons) state.Cells[lesson.Position] = cell;
                        }
                        if (locked) { cell.Opacity = 0.4; ToolTipProperties.SetText(cell, "다른 선생님의 수업 불가 시간은 시간표 담당자만 표시할 수 있습니다."); cell.ClassId = "locked"; }
                        var who = teacher;
                        var tap = new TapGestureRecognizer();
                        tap.Tapped += (_, _) =>
                        {
                            if (state.Marking) { if (!locked && !state.Busy) _ = Act(() => Mark(day, period, who.Key, who.Name, who.Mine)); return; }
                            Pressed(lessons);
                        };
                        cell.GestureRecognizers.Add(tap);
                        body.Add(cell, d * periods + p, r);
                    }
            }
            // The rows share the height of the window: a school-sized week fits, a bigger one scrolls.
            var scroll = new ScrollView { Content = body, Orientation = ScrollOrientation.Vertical };
            scroll.SizeChanged += (_, _) =>
            {
                if (scroll.Height <= 0 || rows.Length == 0) return;
                var height = Math.Clamp(Math.Floor((scroll.Height - rows.Length) / rows.Length), 16, 32);
                foreach (var row in body.RowDefinitions) row.Height = new GridLength(height);
                var size = height >= 26 ? 12 : height >= 20 ? 11 : 10;
                foreach (var label in body.Children.OfType<Label>()) label.FontSize = Microsoft.Maui.Controls.Grid.GetColumn(label) == 0 ? Math.Min(12, size + 1) : size;
            };
            var frame = new Grid { RowDefinitions = { new(GridLength.Auto), new(GridLength.Star) } };
            frame.Add(header, 0, 0); frame.Add(scroll, 0, 1);
            return new Border { Content = frame, Stroke = Line, StrokeThickness = 1, StrokeShape = new RoundRectangle { CornerRadius = 8 }, BackgroundColor = Line };
        }

        // Sending the request sits right under the board; below it, everything this request changes in the order it was done.
        View Record()
        {
            var panel = new VerticalStackLayout { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
            var send = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 8 };
            var reason = new Entry { ClassId = "school-field", Placeholder = "신청 사유 · 시간표 담당자와 본인에게만 보입니다", Text = state.Reason, MaxLength = 500, AutomationId = "mac-board-reason" };
            reason.TextChanged += (_, e) => { state.Reason = e.NewTextValue ?? ""; state.RequestId = null; };
            send.Add(reason);
            var tangle = Tangle();
            var submit = DesktopButton("교체 신청 제출", null, true); submit.AutomationId = "mac-board-submit"; submit.IsEnabled = state.Moves.Count > 0 && tangle is null;
            ToolTipProperties.SetText(submit, state.Moves.Count == 0 ? "표에서 수업을 맞바꾼 뒤 신청할 수 있습니다." : tangle);
            submit.Clicked += async (_, _) => await Act(async () =>
            {
                state.RequestId ??= MacScheduleId();
                await source.Send("api/timetable/swaps", new TimetableSwapCreate(state.RequestId, state.Plan!.Revision, state.Exchanges!, state.Dependencies, state.Reason, state.Vacated));
                state.Moves.Clear(); state.RequestId = null; state.Reason = ""; state.Vacated = null;
                await Load();
                status.Text = "교체 신청을 접수했습니다. 시간표 담당자가 승인하면 시간표에 반영되고 관련 선생님께 알림이 갑니다.";
            });
            send.Add(submit, 1); panel.Add(send);
            var record = new VerticalStackLayout { Spacing = 4 };
            var top = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) } };
            top.Add(Text($"변경 기록 · {state.Moves.Count}건", 13, true));
            if (state.Moves.Count > 0)
            {
                var edits = new HorizontalStackLayout { Spacing = 4 };
                Button Edit(string label, Action change)
                {
                    var button = new Button { Text = label, FontSize = 13, BackgroundColor = Colors.Transparent, BorderWidth = 0, TextColor = Blue, Padding = new Thickness(8, 2) };
                    button.Clicked += async (_, _) => await Act(async () => { change(); state.RequestId = null; await Load(); });
                    return button;
                }
                edits.Add(Edit("마지막 변경 되돌리기", () => state.Moves.RemoveAt(state.Moves.Count - 1)));
                if (state.Moves.Count > 1) edits.Add(Edit("모두 되돌리기", state.Moves.Clear));
                top.Add(edits, 1);
            }
            record.Add(top);
            var lines = new VerticalStackLayout { Spacing = 4 };
            if (state.Moves.Count == 0) { var none = Text("아직 바꾼 수업이 없습니다. 위 표에서 옮길 수업을 누르세요.", 12); none.TextColor = Muted; lines.Add(none); }
            for (var i = 0; i < state.Moves.Count; i++) lines.Add(Text($"{i + 1}. {state.Moves[i].Label}", 12));
            record.Add(new ScrollView { Content = lines, MaximumHeightRequest = 78 });
            panel.Add(DesktopPanel(record, 10, Subtle));
            return panel;
        }

#if MAC_VERIFY && DEBUG
        // The runtime check carries a lesson to the next week the way a teacher does with ›.
        macVerifyCarry = async () =>
        {
            var today = MacScheduleDate(DateTime.UtcNow.AddHours(9).Date);
            bool Ahead(TimetablePlanSlot s) => string.CompareOrdinal(s.Position.Date, today) > 0;
            if (!state.Plan!.Slots.Any(Ahead)) { state.Week = state.Week.AddDays(7); await Load(); }
            var slot = state.Plan!.Slots.Where(Ahead).OrderBy(s => s.Position.Date).ThenBy(s => s.Position.Period).First();
            await PickLesson(slot); state.Carry = state.Pick ?? state.Carry; state.Week = state.Week.AddDays(7); await Load();
            return (state.Options.Count, state.CarryChip?.IsVisible == true, status.Text);
        };
#endif
        await Act(Load);
        if (!MacScheduleActive(source)) return;
        await Navigation.PushAsync(page);
    }
}
