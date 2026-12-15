using System.Text.Json;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Mobile;

public sealed partial class MessengerPage
{
    async Task RoomBookingEditor(MessengerApi source,JsonElement setup,JsonElement? existing,Func<Task> refresh)
    {
        var version=epoch;var today=DateTimeOffset.UtcNow.ToOffset(SchoolDay.KoreaOffset).Date;
        var start=existing is{} old?DateTimeOffset.FromUnixTimeMilliseconds(old.GetProperty("start").GetInt64()).ToOffset(SchoolDay.KoreaOffset):new DateTimeOffset(today.AddDays(1),SchoolDay.KoreaOffset);
        var end=existing is{} oldEnd?DateTimeOffset.FromUnixTimeMilliseconds(oldEnd.GetProperty("end").GetInt64()).ToOffset(SchoolDay.KoreaOffset):start;
        var page=new ContentPage{Title="특별실 예약",BackgroundColor=BackgroundColor};var stack=new VerticalStackLayout{Padding=20,Spacing=12};page.Content=new ScrollView{Content=stack};
        stack.Add(Text("특별실 예약",23,true));stack.Add(Text("1~7교시는 교시로, 7교시가 끝난 16:40부터 23:50까지는 야간 시각을 직접 정해 예약합니다.",13));
        var title=new Entry{Placeholder="예약 제목",MaxLength=200,Text=existing?.GetProperty("title").GetString()};stack.Add(Card(title,10));
        var date=new DatePicker{Date=start.Date,Format="yyyy.MM.dd"};stack.Add(Text("예약 날짜 · 한국 시간",12,true));stack.Add(Card(date,8));
        // Several grades can share one booking (1·2학년 합동); its lessons run from the earliest grade's start to the latest grade's end.
        var saved=existing is{} value?SchoolDay.Grades(value.TryGetProperty("grades",out var list)&&list.ValueKind==JsonValueKind.Array?list.EnumerateArray().Select(x=>x.GetInt32()).Where(x=>x is>=1 and<=3).ToArray():null,value.TryGetProperty("grade",out var g)&&g.ValueKind==JsonValueKind.Number&&g.GetInt32() is>=1 and<=3?g.GetInt32():1):[1];
        var gradeChecks=Enumerable.Range(1,3).Select(n=>new CheckBox{IsChecked=saved.Contains(n)}).ToArray();
        var gradeRow=new FlexLayout{Wrap=Microsoft.Maui.Layouts.FlexWrap.Wrap};for(var n=0;n<3;n++){SemanticProperties.SetDescription(gradeChecks[n],(n+1)+"학년");gradeRow.Add(new HorizontalStackLayout{Margin=new Thickness(0,0,14,0),Children={gradeChecks[n],Text((n+1)+"학년",13)}});}
        var grade=new VerticalStackLayout{Spacing=4,Children={Text("학년 · 여러 학년을 함께 고를 수 있습니다",12,true),gradeRow}};
        int[] Grades()=>Enumerable.Range(1,3).Where(n=>gradeChecks[n-1].IsChecked).ToArray();
        var first=new Picker{Title="시작 교시"};var last=new Picker{Title="마지막 교시"};SchoolPeriod[] periods=[];
        void Choices()
        {
            var oldFirst=first.SelectedIndex>=0&&first.SelectedIndex<periods.Length?periods[first.SelectedIndex].Number:0;var oldLast=last.SelectedIndex>=0&&last.SelectedIndex<periods.Length?periods[last.SelectedIndex].Number:0;
            periods=SchoolDay.Lessons(Grades() is{Length:>0} chosen?chosen:[1],7);first.ItemsSource=last.ItemsSource=periods.Select(p=>p.Name).ToArray();
            first.SelectedIndex=Math.Max(0,Array.FindIndex(periods,p=>oldFirst>0?p.Number==oldFirst:p.Start==start.ToString("HH:mm")));
            last.SelectedIndex=Math.Max(first.SelectedIndex,Array.FindIndex(periods,p=>oldLast>0?p.Number==oldLast:p.End==end.ToString("HH:mm")));
        }
        foreach(var check in gradeChecks)check.CheckedChanged+=(_,_)=>Choices();Choices();
        // 교시로 / 야간: the evening is booked by the clock in 10-minute steps.
        var night=existing is{} wasNight?SchoolDay.IsNight(wasNight.GetProperty("start").GetInt64()):false;
        var times=SchoolDay.NightTimes();var from=new Picker{Title="시작 시각",ItemsSource=times[..^1]};var until=new Picker{Title="끝 시각",ItemsSource=times[1..]};
        from.SelectedIndex=Math.Max(0,Array.IndexOf(times,night?start.ToString("HH:mm"):"18:00"));until.SelectedIndex=Math.Max(0,Array.IndexOf(times,night?end.ToString("HH:mm"):"20:00")-1);
        var byLesson=new Button{Text="교시로",CornerRadius=12};var byClock=new Button{Text="야간 · 시각 직접",CornerRadius=12};
        var modes=new Grid{ColumnDefinitions={new(GridLength.Star),new(GridLength.Star)},ColumnSpacing=8};modes.Add(byLesson);modes.Add(byClock,1);stack.Add(modes);
        var lessonBox=new VerticalStackLayout{Spacing=12,Children={Card(grade,8),Card(first,8),Card(last,8)}};var clockBox=new VerticalStackLayout{Spacing=12,Children={Card(from,8),Card(until,8)}};stack.Add(lessonBox);stack.Add(clockBox);
        void Mode(bool clock){night=clock;lessonBox.IsVisible=!clock;clockBox.IsVisible=clock;byLesson.BackgroundColor=clock?Colors.Transparent:Blue;byLesson.TextColor=clock?Blue:Colors.White;byClock.BackgroundColor=clock?Blue:Colors.Transparent;byClock.TextColor=clock?Colors.White:Blue;}
        byLesson.Clicked+=(_,_)=>Mode(false);byClock.Clicked+=(_,_)=>Mode(true);Mode(night);
        var rooms=setup.GetProperty("rooms").EnumerateArray().Where(r=>r.GetProperty("active").GetBoolean()).ToArray();var room=new Picker{Title="특별실",ItemsSource=rooms.Select(r=>r.GetProperty("name").GetString()!).ToArray(),SelectedIndex=existing is{} row?Array.FindIndex(rooms,r=>r.GetProperty("id").GetString()==row.GetProperty("roomId").GetString()):rooms.Length>0?0:-1};stack.Add(Card(room,8));
        stack.Add(Text("여러 교시를 고르면 사이의 쉬는 시간도 예약에 들어갑니다. 야간은 10분 단위입니다.",12));
        var error=Text("",13);error.TextColor=Color.FromArgb("#A53A38");stack.Add(error);
        var client=existing?.GetProperty("clientId").GetString()??Guid.NewGuid().ToString("N");var save=new Button{Text="특별실 예약 저장",BackgroundColor=Blue,TextColor=Colors.White,CornerRadius=14,MinimumHeightRequest=48};
        save.Clicked+=async(_,_)=>
        {
            if(!Current(source,version)||!save.IsEnabled)return;page.Content.IsEnabled=false;save.IsEnabled=false;
            try
            {
                if(date.Date is not{} day||room.SelectedIndex<0)throw new InvalidOperationException("날짜와 특별실을 고르세요.");
                string begin,finish;
                if(night){if(from.SelectedIndex<0||until.SelectedIndex<0||string.CompareOrdinal((string)from.SelectedItem,(string)until.SelectedItem)>=0)throw new InvalidOperationException("끝 시각을 시작 시각보다 늦게 정하세요.");begin=(string)from.SelectedItem;finish=(string)until.SelectedItem;}
                else{if(Grades().Length==0)throw new InvalidOperationException("학년을 하나 이상 고르세요.");if(first.SelectedIndex<0||last.SelectedIndex<first.SelectedIndex)throw new InvalidOperationException("마지막 교시를 시작 교시와 같거나 뒤로 고르세요.");begin=periods[first.SelectedIndex].Start;finish=periods[last.SelectedIndex].End;}
                var packet=new OfficeBookingRequest(client,rooms[room.SelectedIndex].GetProperty("id").GetString()!,title.Text??"",SchoolDay.Timestamp(day,begin),SchoolDay.Timestamp(day,finish),existing?.GetProperty("revision").GetInt32()??0,(Grades() is{Length:>0} picked?picked:[1])[0],Grades() is{Length:>0} all?all:[1]);
                await source.Send("api/office/bookings"+(existing is{} oldRow?"/"+oldRow.GetProperty("id").GetString():""),packet);if(!Current(source,version))return;await Navigation.PopAsync();await refresh();
            }
            catch(Exception e){if(Current(source,version))error.Text=e.Message;}finally{if(Current(source,version)){page.Content.IsEnabled=true;save.IsEnabled=true;}}
        };
        stack.Add(save);await Navigation.PushAsync(page);
    }
    async Task OfficeRooms(MessengerApi source)
    {
        var version=epoch;var setup=await source.Get("api/office/setup");if(!Current(source,version))return;
        if(!setup.GetProperty("roomManager").GetBoolean())throw new InvalidOperationException("특별실 운영 담당 권한이 필요합니다.");
        var page=new ContentPage{Title="특별실 목록 설정",BackgroundColor=BackgroundColor};var stack=new VerticalStackLayout{Padding=20,Spacing=12};page.Content=new ScrollView{Content=stack};stack.Add(Text("특별실 목록 설정",23,true));
        stack.Add(Text("이름·위치를 수정하고 신규 예약을 허용하거나 중지합니다. 중지해도 기존 기록은 유지합니다.",13));
        foreach(var row in setup.GetProperty("rooms").EnumerateArray())
        {
            var details=new VerticalStackLayout{Spacing=8};var name=new Entry{Text=row.GetProperty("name").GetString(),MaxLength=80,Placeholder="특별실 이름"};var location=new Entry{Text=row.GetProperty("location").GetString(),MaxLength=100,Placeholder="위치"};var active=new Switch{IsToggled=row.GetProperty("active").GetBoolean()};details.Add(name);details.Add(location);details.Add(Text("신규 예약 허용",12));details.Add(active);
            details.Add(MakeAction("특별실 설정 저장",async()=>{await source.Send("api/office/rooms/"+row.GetProperty("id").GetString(),new OfficeRoomRequest(name.Text??"",location.Text??"",active.IsToggled,row.GetProperty("revision").GetInt32()));if(!Current(source,version))return;await Navigation.PopAsync();await OfficeRooms(source);}));stack.Add(Card(details));
        }
        await Navigation.PushAsync(page);
    }
}
