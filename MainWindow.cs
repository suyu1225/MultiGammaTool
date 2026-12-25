using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Windows.Controls.Primitives;

namespace MultiGamma;
public static class Program {
    [STAThread] public static void Main(string[] args){
        if(args.Length==2&&args[0]=="--probe"){
            var nv=new NvBackend();
            var devices=Display.List();var report=devices.Select(m=>new{m.Name,m.Device,m.Width,m.Height,m.Primary,Gamma=Display.Usable(Display.Read(m.Device)),IndependentNvHandle=nv.GetHandle(m.Device)!=IntPtr.Zero&&devices.Count(x=>nv.GetHandle(x.Device)==nv.GetHandle(m.Device))==1,Dvc=nv.ReadDvc(nv.GetHandle(m.Device)) is not null,Hue=nv.ReadHue(nv.GetHandle(m.Device)) is not null});
            File.WriteAllText(args[1],JsonSerializer.Serialize(new{Nvidia=nv.Available,Displays=report},new JsonSerializerOptions{WriteIndented=true}));return;
        }
        if(args.Length==2&&args[0]=="--self-test"){
            var baseLut=Enumerable.Range(0,768).Select(i=>(ushort)((i%256)*257)).ToArray();
            var neutral=new ColorProfile();var actual=neutral.Ramp(baseLut);
            var p=new ColorProfile();p.Gamma[0]=1.4;var r=p.Ramp(baseLut);
            bool ok=actual.SequenceEqual(baseLut)&&r[128]>baseLut[128]&&r.Skip(256).SequenceEqual(baseLut.Skip(256))&&Enumerable.Range(0,3).All(c=>Enumerable.Range(1,255).All(i=>r[c*256+i]>=r[c*256+i-1]));
            var bright=new ColorProfile();bright.Brightness=[140,140,140];var b40=bright.Ramp(baseLut);bright.Brightness=[160,160,160];var b60=bright.Ramp(baseLut);ok &= b40[128]>baseLut[128]&&b60[128]>b40[128]&&b60[255]==65535&&b60[0]==0;ok &= MainWindow.ParseKey("F4",out var m,out var v)&&m==0&&v==0x73&&MainWindow.ParseKey("Ctrl+Alt+F9",out m,out v)&&m==3&&!MainWindow.ParseKey("A",out _,out _);ok &= new Settings{Bindings=[]}.EffectiveBindings().Count==0;var snap=new ColorProfile{Gamma=[1.2,.9,1.3],Brightness=[120,130,110],Contrast=[90,110,100],Gain=[95,100,105],Vibrance=65,Hue=12};var stored=new HotkeyBinding("F4","Profile","TEST",0,snap.Copy(),"游戏");snap.Gamma[0]=1.7;snap.Brightness[1]=60;var round=JsonSerializer.Deserialize<HotkeyBinding>(JsonSerializer.Serialize(stored));ok &= round?.Profile?.Valid()==true&&round.Profile.Gamma.SequenceEqual(new[]{1.2,.9,1.3})&&round.Profile.Brightness.SequenceEqual(new double[]{120,130,110})&&round.Profile.Contrast.SequenceEqual(new double[]{90,110,100})&&round.Profile.Gain.SequenceEqual(new double[]{95,100,105})&&round.Profile.Vibrance==65&&round.Profile.Hue==12&&round.Target=="TEST";File.WriteAllText(args[1],ok?"PASS: identity, gamma, RGB isolation, monotonic LUT, brightness +40/+60, F4 and combo parsing, clear bindings, full profile serialization and snapshot isolation":"FAIL");return;
        }
        const string instanceName = @"Local\MultiGamma.Desktop";
        using var activate = new System.Threading.EventWaitHandle(
            false, System.Threading.EventResetMode.AutoReset, instanceName + ".Activate");
        using var instance = new System.Threading.Mutex(true, instanceName, out bool firstInstance);
        if (!firstInstance)
        {
            activate.Set();
            return;
        }

        try
        {
            var app = new Application();
            var window = new MainWindow();
            var activation = System.Threading.ThreadPool.RegisterWaitForSingleObject(
                activate, (_, _) => window.Dispatcher.BeginInvoke(new Action(window.ShowWindow)),
                null, System.Threading.Timeout.Infinite, executeOnlyOnce: false);
            try
            {
                app.Run(window);
            }
            finally
            {
                activation.Unregister(null);
            }
        }
        finally
        {
            instance.ReleaseMutex();
        }
    }
}
internal sealed record Snapshot(MonitorInfo Monitor,ushort[]? Ramp,int? Dvc,int? Hue);
internal sealed class MainWindow : Window {
    static readonly Uri AppIconUri = new("pack://application:,,,/MultiGamma;component/MultiGamma.ico");
    System.Drawing.Icon? trayIcon;
    readonly NvBackend nv=new(); readonly Settings settings=Settings.Read();
    List<MonitorInfo> monitors=new(); readonly Dictionary<string,ColorProfile> drafts=new(); readonly Dictionary<string,ColorProfile> applied=new();
    readonly Dictionary<string,Snapshot> original=new(); Dictionary<string,Snapshot>? pending;
    sealed class MainView {
        public readonly ListBox Displays = new();
        public readonly StackPanel Controls = new();
        public readonly TextBlock Title = new(), Status = new(), Detail = new();
        public readonly ComboBox Channel = new();
    }
    MainView? view;
    int selectedIndex = -1;
    int channelIndex;
    string statusText = "";
    string StatusText {
        get => statusText;
        set {
            statusText = value;
            if (view is { } current) current.Status.Text = value;
        }
    }
    readonly string journal=Path.Combine(Settings.Folder,"recovery.json");
    bool building; HwndSource? source; readonly Dictionary<int,HotkeyBinding> registered=new(); bool exiting; System.Windows.Forms.NotifyIcon? tray;
    static Brush B(string hex)=>new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
    static readonly Brush Bg=B("#10151D"),Panel=B("#19212C"),Line=B("#313E4E"),White=B("#F0F5FA"),Muted=B("#A8B7C7"),Accent=B("#78CFE1");
    MonitorInfo? Selected => selectedIndex >= 0 && selectedIndex < monitors.Count ? monitors[selectedIndex] : null;
    public MainWindow(){
        Title="MultiGamma · 多屏色彩控制";Width=1000;Height=780;MinWidth=860;MinHeight=640;Background=Bg;Foreground=White;FontFamily=new FontFamily("Microsoft YaHei UI");
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        Icon = BitmapFrame.Create(AppIconUri);
        SourceInitialized+=(_,_)=>{source=(HwndSource)PresentationSource.FromVisual(this);source.AddHook(WndProc);if(!RegisterKeys(settings))StatusText="快捷键未注册：存在冲突，请打开快捷键设置。";};
        Closing+=(_,e)=>{if(!exiting){e.Cancel=true;HideToTray();return;}CancelPreview();if(!RestoreAll()&&MessageBox.Show("部分屏幕未能恢复。仍要退出吗？","MultiGamma",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes){e.Cancel=true;exiting=false;}}; StateChanged+=(_,_)=>{if(WindowState==WindowState.Minimized)HideToTray();};
        Closed+=(_,_)=>{Unregister();source?.RemoveHook(WndProc);if(tray!=null){tray.Visible=false;tray.Dispose();}trayIcon?.Dispose();};
        Refresh();
        BuildView();
        Loaded+=(_,_)=>{SetupTray();CheckRecovery();};
    }
    void BuildView(){
        var current = new MainView();
        view = current;
        var list = current.Displays;
        var title = current.Title;
        var detail = current.Detail;
        var channel = current.Channel;
        var status = current.Status;
        status.Text = StatusText;
        var root=new DockPanel{Margin=new Thickness(24)};Content=root;
        var heading=new StackPanel{Margin=new Thickness(0,0,0,18)};
        heading.Children.Add(T("MultiGamma",30,true));heading.Children.Add(T("多屏幕色彩控制  /  SDR 调色原型",13,false,Muted));DockPanel.SetDock(heading,Dock.Top);root.Children.Add(heading);
        var footer=new StackPanel{Margin=new Thickness(0,16,0,0)};
        status.Foreground=Accent;status.TextWrapping=TextWrapping.Wrap;status.FontSize=13;footer.Children.Add(status);
        var actions=new WrapPanel{Margin=new Thickness(0,10,0,0)};footer.Children.Add(actions);
        actions.Children.Add(Button("恢复全部",()=>RestoreAll()));actions.Children.Add(Button("应用当前配置",()=>{if(Selected is MonitorInfo m)CommitProfile(m,Draft(m).Copy(),"应用",true);}));
        actions.Children.Add(Button("保存配置",SaveProfile));actions.Children.Add(Button("绑定当前效果",BindCurrentEffect));actions.Children.Add(Button("快捷键",HotkeyDialog));actions.Children.Add(Button("刷新显示器",Refresh));actions.Children.Add(Button("后台运行",HideToTray));
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var columns=new Grid();columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(275)});columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(16)});columns.ColumnDefinitions.Add(new ColumnDefinition());
        root.Children.Add(columns);
        var left=new StackPanel();left.Children.Add(T("显示器",18,true));left.Children.Add(T("选择独立输出设备",12,false,Muted));
        list.Background=Panel;list.Foreground=White;list.BorderBrush=Line;list.Margin=new Thickness(0,12,0,12);
        left.Children.Add(list);left.Children.Add(Button("识别当前显示器",Identify));left.Children.Add(T("滑块与快捷键实时调色。点击恢复全部返回原始状态。关闭窗口仅隐藏到托盘，真正退出时恢复色彩。",12,false,Muted));
        columns.Children.Add(Card(left));
        var right=new StackPanel();title.FontSize=22;title.FontWeight=FontWeights.SemiBold;right.Children.Add(title);
        detail.Foreground=Muted;detail.TextWrapping=TextWrapping.Wrap;detail.Margin=new Thickness(0,4,0,14);right.Children.Add(detail);
        var selector=new DockPanel{Margin=new Thickness(0,0,0,10)};selector.Children.Add(T("色彩通道",14,true));
        foreach(var s in new[]{"全部 RGB","红色 R","绿色 G","蓝色 B"})channel.Items.Add(s);channel.SelectedIndex=channelIndex;channel.Width=150;channel.Margin=new Thickness(12,0,0,0);selector.Children.Add(channel);right.Children.Add(selector);
        right.Children.Add(current.Controls);
        right.Children.Add(T("灰阶与色彩预览",13,true));
        var gray = new LinearGradientBrush(Colors.Black, Colors.White, new Point(0, 0), new Point(1, 0));
        gray.Freeze();
        right.Children.Add(new Border{Height=38, Margin=new Thickness(0,8,0,0), Background=gray});
        var colors=new UniformGrid{Rows=1,Columns=6,Height=24,Margin=new Thickness(0,3,0,0)};foreach(var c in new[]{"#CC3333","#D5BC3A","#38B870","#40BEC4","#3769DA","#B24BCC"})colors.Children.Add(new Border{Background=B(c)});right.Children.Add(colors);
        right.Children.Add(T("色带用于肉眼对比；滑块直接更改系统输出。HDR、镜像输出及其他校色软件可能干扰结果。",12,false,Muted));
        var sc=new ScrollViewer{Content=Card(right),VerticalScrollBarVisibility=ScrollBarVisibility.Auto};Grid.SetColumn(sc,2);columns.Children.Add(sc);
        UpdateDisplayList(current);
        list.SelectionChanged += (_, _) => {
            if (view == current && !building) SelectDisplay(list.SelectedIndex);
        };
        channel.SelectionChanged += (_, _) => {
            if (view != current || building) return;
            channelIndex = channel.SelectedIndex;
            Render();
        };
        Render();
    }
    static TextBlock T(string text,double size=14,bool bold=false,Brush? color=null)=>new(){Text=text,FontSize=size,FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal,Foreground=color??White,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,3)};
    static Border Card(UIElement child)=>new(){Background=Panel,BorderBrush=Line,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(12),Padding=new Thickness(16),Child=child};
    static void Configure(Button b,string label,Action action){b.Content=label;b.Padding=new Thickness(13,8,13,8);b.Margin=new Thickness(0,0,7,6);b.Background=B("#263545");b.Foreground=White;b.BorderBrush=Line;b.Click+=(_,_)=>action();}
    static Button Button(string label,Action action){var b=new Button();Configure(b,label,action);return b;}
    IntPtr Handle(MonitorInfo m){var h=nv.GetHandle(m.Device);return h!=IntPtr.Zero&&monitors.Count(x=>nv.GetHandle(x.Device)==h)==1?h:IntPtr.Zero;}
    Snapshot Capture(MonitorInfo m){
        var h=Handle(m);return new(m,Display.Read(m.Device),nv.ReadDvc(h)?.Current,(int?)nv.ReadHue(h)?.Current);
    }
    bool SameTopology()=>Display.List().Select(m=>m.Device+"|"+m.Id).OrderBy(x=>x).SequenceEqual(monitors.Select(m=>m.Device+"|"+m.Id).OrderBy(x=>x));
    void Refresh(){
        if(pending!=null)CancelPreview();if(original.Count>0&&!RestoreAll())return;
        if (queuedMonitor != null) Debounced(null, EventArgs.Empty);
        applied.Clear();
        monitors = Display.List();
        selectedIndex = monitors.Count == 0 ? -1 : Math.Max(0, monitors.FindIndex(m => m.Primary));
        if (view is { } current) UpdateDisplayList(current);
        Render();
        StatusText=$"检测到 {monitors.Count} 块显示器 · "+(nv.Available?"NVIDIA NVAPI 已加载":"通用 Windows LUT 模式");
    }
    void UpdateDisplayList(MainView current){
        var list = current.Displays;
        building = true;
        var template=new DataTemplate(typeof(MonitorInfo));var f=new FrameworkElementFactory(typeof(StackPanel));f.SetValue(StackPanel.MarginProperty,new Thickness(6,5,6,5));
        foreach(var prop in new[]{"Name","Device","Width"}){var el=new FrameworkElementFactory(typeof(TextBlock));el.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding(prop){StringFormat=prop=="Width"?"宽度 {0} px":null});el.SetValue(TextBlock.ForegroundProperty,White);el.SetValue(TextBlock.FontSizeProperty,prop=="Name"?15.0:11.0);f.AppendChild(el);}template.VisualTree=f;
        list.ItemTemplate = template;
        list.ItemsSource = monitors;
        list.SelectedIndex = selectedIndex;
        building = false;
    }
    void SelectDisplay(int index){
        if (queuedMonitor != null) Debounced(null, EventArgs.Empty);
        CancelPreview();
        selectedIndex = index;
        if (view is { } current) {
            building = true;
            current.Displays.SelectedIndex = index;
            building = false;
        }
        Render();
    }
    ColorProfile Draft(MonitorInfo m){
        if(!drafts.TryGetValue(m.Id,out var p)){
            p=settings.Profiles.TryGetValue(m.Id,out var saved)&&saved.Valid()?saved.Copy():new();
            var h=Handle(m);p.Vibrance??=nv.ReadDvc(h)?.Current;p.Hue??=(int?)nv.ReadHue(h)?.Current;drafts[m.Id]=p;
        }return p;
    }
    void Render(){
        if (view is not { } currentView) return;
        var controls = currentView.Controls;
        var title = currentView.Title;
        var detail = currentView.Detail;
        building=true;controls.Children.Clear();
        if(Selected is not MonitorInfo m){title.Text="没有可用显示器";detail.Text="";building=false;return;}
        var profile=Draft(m);var h=Handle(m);var dvc=nv.ReadDvc(h);var hue=nv.ReadHue(h);bool lut=Display.Usable(Display.Read(m.Device));
        title.Text=m.Name+(m.Primary?"  ·  主屏":"");detail.Text=$"{m.Width} × {m.Height}  |  {m.Device}  |  "+(lut?"LUT 可读取":"LUT 不可用")+"  |  "+(dvc!=null?"数字亮丽可读取":"无数字亮丽接口");
        int[] indices=channelIndex<=0?[0,1,2]:[channelIndex-1];
        void Add(string label,double[] a,double min,double max,double step,string format){
            var v=a[indices[0]];SliderRow(controls, label,min,max,v,step,format,lut,w=>{foreach(int i in indices)a[i]=w;LiveUpdate();});
        }
        Add("Gamma",profile.Gamma,.6,1.8,.01,"0.00");Add("亮度",profile.Brightness,40,160,1,"0");Add("对比度",profile.Contrast,70,130,1,"0");Add("通道增益",profile.Gain,70,115,1,"0");
        if(dvc is NvBackend.DvcInfo dv){int current=profile.Vibrance??dv.Current;SliderRow(controls, "数字亮丽 / 饱和度",dv.Min,dv.Max,Math.Clamp(current,dv.Min,dv.Max),1,"0",true,w=>{profile.Vibrance=(int)w;LiveUpdate();});}
        else controls.Children.Add(T("数字亮丽：驱动未开放或未检测到支持。",12,false,Muted));
        if(hue!=null)SliderRow(controls, "色调 °",0,359,Math.Clamp(profile.Hue??0,0,359),1,"0",true,w=>{profile.Hue=(int)w;LiveUpdate();});
        else controls.Children.Add(T("色调：驱动未开放或未检测到支持。",12,false,Muted));
        controls.Children.Add(Button("恢复当前屏幕",()=>ExecuteBinding(new HotkeyBinding("恢复","Default",m.Id,0))));
        building=false;
    }
    void SliderRow(StackPanel controls, string label,double min,double max,double val,double step,string fmt,bool enabled,Action<double> change){
        var head=new DockPanel();head.Children.Add(T(label,14,true));
        var current=T(val.ToString(fmt),14,false,Accent);current.HorizontalAlignment=HorizontalAlignment.Right;head.Children.Add(current);controls.Children.Add(head);
        var s=new Slider{Minimum=min,Maximum=max,Value=Math.Clamp(val,min,max),TickFrequency=step,IsSnapToTickEnabled=true,IsEnabled=enabled,Margin=new Thickness(0,1,0,12),Foreground=Accent};
        s.ValueChanged+=(_,e)=>{current.Text=e.NewValue.ToString(fmt);if(!building)change(e.NewValue);};controls.Children.Add(s);
    }
    void SaveProfile(){if(Selected is not MonitorInfo m)return;settings.Profiles[m.Id]=Draft(m).Copy();try{settings.Save();StatusText="已保存当前屏幕配置（下次打开不会自动应用）。";}catch(Exception e){StatusText="保存失败："+e.Message;}}
    bool RestoreSnapshot(Snapshot s){
        var current=Display.List().FirstOrDefault(x=>x.Id==s.Monitor.Id&&x.Device==s.Monitor.Device);
        if(current==null)return false;
        bool ok=true;var h=Handle(current);
        if(Display.Usable(s.Ramp)&&!Display.Matches(Display.Read(current.Device),s.Ramp!))ok &= Display.Write(current.Device,s.Ramp!)&&Display.Matches(Display.Read(current.Device),s.Ramp!);
        if(s.Dvc is int d&&nv.ReadDvc(h)?.Current!=d)ok &= nv.WriteDvc(h,d);
        if(s.Hue is int u&&nv.ReadHue(h)?.Current!=u)ok &= nv.WriteHue(h,u);
        return ok;
    }
    bool RestoreSet(Dictionary<string,Snapshot> set){bool ok=true;foreach(var s in set.Values)ok &= RestoreSnapshot(s);return ok;}
    bool Apply(MonitorInfo m){
        if(pending==null||!SameTopology())return false;
        var p=Draft(m);var s=original[m.Id];var h=Handle(m);
        if(Display.Usable(s.Ramp)){
            var r=p.Ramp(s.Ramp!);var current=Display.Read(m.Device);
            if(!Display.Matches(current,r)&&(!Display.Write(m.Device,r)||!Display.Matches(Display.Read(m.Device),r)))return false;
        }
        if(s.Dvc!=null&&p.Vibrance is int d&&nv.ReadDvc(h)?.Current!=d&&!nv.WriteDvc(h,d))return false;
        if(s.Hue!=null&&p.Hue is int u&&nv.ReadHue(h)?.Current!=u&&!nv.WriteHue(h,u))return false;
        foreach(var other in pending.Values.Where(x=>x.Monitor.Id!=m.Id)){
            if(Display.Usable(other.Ramp)&&!Display.Matches(Display.Read(other.Monitor.Device),other.Ramp!))return false;
            var oh=Handle(other.Monitor);
            if(other.Dvc!=null&&nv.ReadDvc(oh)?.Current!=other.Dvc)return false;
            if(other.Hue!=null&&nv.ReadHue(oh)?.Current!=other.Hue)return false;
        }
        return true;
    }
    DispatcherTimer? debounce; MonitorInfo? queuedMonitor; ColorProfile? queuedProfile;
    void LiveUpdate(){
        if(Selected is not MonitorInfo m)return;
        queuedMonitor=m;queuedProfile=Draft(m).Copy();
        if(debounce==null){debounce=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(180)};debounce.Tick+=Debounced;}
        if(!debounce.IsEnabled)debounce.Start();
    }
    void Debounced(object? sender,EventArgs e){
        debounce?.Stop();var m=queuedMonitor;var p=queuedProfile;queuedMonitor=null;queuedProfile=null;
        if(m!=null&&p!=null)CommitProfile(m,p,"实时调整",false);
    }
    void ClearQueued(){debounce?.Stop();queuedMonitor=null;queuedProfile=null;}
    void CancelPreview(){if(pending==null)return;bool ok=RestoreSet(pending);pending=null;StatusText=ok?"已恢复操作前状态。":"部分参数未能恢复，请点击恢复全部或在显卡面板中重置。";}
    bool RestoreAll(){
        ClearQueued();CancelPreview();bool hadOriginal=original.Count>0;bool ok=!hadOriginal||RestoreSet(original);
        if(ok){
            original.Clear();applied.Clear();foreach(var m in monitors){var h=Handle(m);drafts[m.Id]=new ColorProfile{Vibrance=nv.ReadDvc(h)?.Current,Hue=(int?)nv.ReadHue(h)?.Current};}
            if(hadOriginal){try{File.Delete(journal);}catch{}}Render();
        }
        StatusText=ok?"已恢复所有屏幕的原始色彩。":"部分屏幕未能恢复，请检查连接后重试。";return ok;
    }
    void CheckRecovery(){if(!File.Exists(journal))return;try{var data=JsonSerializer.Deserialize<Dictionary<string,Snapshot>>(File.ReadAllText(journal));if(data==null||data.Count==0)return;if(MessageBox.Show("检测到上一次未正常退出的色彩恢复记录。是否恢复原始参数？","MultiGamma",MessageBoxButton.YesNo,MessageBoxImage.Warning)==MessageBoxResult.Yes){foreach(var pair in data)original[pair.Key]=pair.Value;RestoreAll();}else{StatusText="未自动恢复上次记录。只有主动调色才会更改屏幕。";}}catch(Exception e){StatusText="恢复记录读取失败："+e.Message;}}
    void Identify(){
        if(Selected is not MonitorInfo m)return;
        var w=new Window{Width=260,Height=155,WindowStyle=WindowStyle.None,ResizeMode=ResizeMode.NoResize,Topmost=true,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.Manual,Background=B("#143B54"),Content=new TextBlock{Text=(monitors.IndexOf(m)+1).ToString(),FontSize=90,Foreground=White,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center}};
        w.SourceInitialized+=(_,_)=>{var hwnd=new WindowInteropHelper(w).Handle;SetWindowPos(hwnd,new IntPtr(-1),m.X+30,m.Y+30,260,155,0x10);};w.Show();var t=new DispatcherTimer{Interval=TimeSpan.FromSeconds(2)};t.Tick+=(_,_)=>{t.Stop();w.Close();};t.Start();
    }
    [DllImport("user32.dll")]static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int cx,int cy,uint flags);
    [DllImport("user32.dll")]static extern bool RegisterHotKey(IntPtr hwnd,int id,uint mod,uint vk);
    [DllImport("user32.dll")]static extern bool UnregisterHotKey(IntPtr hwnd,int id);
    internal static bool ParseKey(string s,out uint mod,out uint vk){
        mod=0;vk=0;var parts=s.Split('+',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length<1)return false;
        foreach(string a in parts.SkipLast(1)){switch(a.ToLowerInvariant()){case "ctrl":case "control":mod|=2;break;case "alt":mod|=1;break;case "shift":mod|=4;break;case "win":mod|=8;break;default:return false;}}
        if(!Enum.TryParse<Key>(parts.Last(),true,out var k)||k==Key.None)return false;vk=(uint)KeyInterop.VirtualKeyFromKey(k);return vk!=0&&(mod!=0||k>=Key.F1&&k<=Key.F24);
    }

    void Unregister(){if(source!=null)foreach(var id in registered.Keys)UnregisterHotKey(source.Handle,id);registered.Clear();}
    string registrationError="";
    bool RegisterKeys(Settings s){
        if(source==null)return false;Unregister();
        int i=100;var seen=new HashSet<(uint,uint)>();
        foreach(var binding in s.EffectiveBindings()){
            if(!ParseKey(binding.Key,out uint mod,out uint vk)||!seen.Add((mod,vk))||!RegisterHotKey(source.Handle,i,mod|0x4000,vk)){
                registrationError=binding.Key;Unregister();return false;
            }
            registered[i++]=binding;
        }
        return true;
    }
    IntPtr WndProc(IntPtr hwnd,int msg,IntPtr wp,IntPtr lp,ref bool handled){
        if(msg==0x0312&&registered.TryGetValue(wp.ToInt32(),out var b)){handled=true;try{ExecuteBinding(b);}catch(Exception e){StatusText="快捷键操作失败："+e.Message;Notify(StatusText);}}
        return IntPtr.Zero;
    }
    void Notify(string message){StatusText=message;}
    void ExecuteBinding(HotkeyBinding b){
        if(b.Action=="Preview"||b.Action=="Apply"){if(Selected is MonitorInfo am)CommitProfile(am,Draft(am).Copy(),"应用",true);return;}
        if(b.Action=="RestoreAll"){RestoreAll();Notify(StatusText);return;}
        if(b.Action=="Next"){if(monitors.Count>0)SelectDisplay((selectedIndex+1)%monitors.Count);return;}
        var m=b.Target switch{"Selected"=>Selected,"Primary"=>monitors.FirstOrDefault(x=>x.Primary),_=>monitors.FirstOrDefault(x=>x.Id==b.Target)};
        if(m==null||!SameTopology()){Notify("目标显示器不在线，请刷新显示器。");StatusText="目标显示器不在线，请刷新显示器。";return;}
        ClearQueued();CancelPreview();
        var last=applied.TryGetValue(m.Id,out var active)?active.Copy():new ColorProfile{Vibrance=nv.ReadDvc(Handle(m))?.Current,Hue=(int?)nv.ReadHue(Handle(m))?.Current};
        var next=last.Copy();
        if(b.Action=="Profile"){if(b.Profile==null||!b.Profile.Valid()){StatusText="该快捷键没有有效的色彩快照。";Notify(StatusText);return;}next=b.Profile.Copy();}else if(b.Action=="Default"){
            next=new ColorProfile{Vibrance=original.TryGetValue(m.Id,out var orig)?orig.Dvc:last.Vibrance,Hue=original.TryGetValue(m.Id,out orig)?orig.Hue:last.Hue};
        }else{
            var v=b.Value;if(!double.IsFinite(v))return;
            switch(b.Action){
                case "BrightnessPreset":for(int i=0;i<3;i++)next.Brightness[i]=Math.Clamp(100+v,40,160);break;
                case "BrightnessDelta":for(int i=0;i<3;i++)next.Brightness[i]=Math.Clamp(next.Brightness[i]+v,40,160);break;
                case "GammaPreset":for(int i=0;i<3;i++)next.Gamma[i]=Math.Clamp(v,.6,1.8);break;
                case "GammaDelta":for(int i=0;i<3;i++)next.Gamma[i]=Math.Clamp(next.Gamma[i]+v,.6,1.8);break;
                case "ContrastPreset":for(int i=0;i<3;i++)next.Contrast[i]=Math.Clamp(100+v,70,130);break;
                case "ContrastDelta":for(int i=0;i<3;i++)next.Contrast[i]=Math.Clamp(next.Contrast[i]+v,70,130);break;
                default:return;
            }
        }
        CommitProfile(m,next,b.Key,true);
    }
    void CommitProfile(MonitorInfo m,ColorProfile next,string label,bool updateUI){
        if(!SameTopology()||!monitors.Any(x=>x.Id==m.Id)){StatusText="屏幕拓扑已变化，请刷新。";Notify(StatusText);return;}
        if(!Display.Usable(Display.Read(m.Device))){StatusText="此屏幕无法读取 LUT，未执行调色。";Notify(StatusText);return;}
        ClearQueued();CancelPreview();
        var old=applied.TryGetValue(m.Id,out var curr)?curr.Copy():new ColorProfile{Vibrance=nv.ReadDvc(Handle(m))?.Current,Hue=(int?)nv.ReadHue(Handle(m))?.Current};
        pending=monitors.ToDictionary(x=>x.Id,Capture);foreach(var pair in pending)original.TryAdd(pair.Key,pair.Value);
        try{
            Directory.CreateDirectory(Settings.Folder);File.WriteAllText(journal+".tmp",JsonSerializer.Serialize(original));File.Move(journal+".tmp",journal,true);
        }catch(Exception e){pending=null;StatusText="无法保存安全恢复记录，未修改屏幕："+e.Message;Notify(StatusText);return;}
        var draft=drafts.TryGetValue(m.Id,out var d)?d:null;drafts[m.Id]=next;
        bool ok=false;
        try{ok=Apply(m);}catch{ok=false;}
        if(!ok){CancelPreview();drafts[m.Id]=old;StatusText="调色未通过驱动读回检查，已尝试回滚。";Notify(StatusText);if(Selected?.Id==m.Id)Render();return;}
        pending=null;applied[m.Id]=next.Copy();
        if(!updateUI&&draft!=null)drafts[m.Id]=draft; // existing slider handlers keep their profile references
        StatusText=$"{label} · {m.Name} ({m.Device}) · 亮度 {next.Brightness[0]:0} / Gamma {next.Gamma[0]:0.00}";
        if(updateUI&&Selected?.Id==m.Id)Render();
    }
    MonitorInfo? ResolveTarget(string target)=>target=="Selected"?Selected:target=="Primary"?monitors.FirstOrDefault(x=>x.Primary):monitors.FirstOrDefault(x=>x.Id==target);
    ColorProfile SnapshotEffect(MonitorInfo m){
        // Snapshot the last successfully applied application parameters, not a mutable draft.
        var p=applied.TryGetValue(m.Id,out var active)?active.Copy():new ColorProfile();
        var h=Handle(m);p.Vibrance=nv.ReadDvc(h)?.Current;p.Hue=(int?)nv.ReadHue(h)?.Current;return p;
    }
    static string EffectSummary(ColorProfile p){
        static string RGB(double[] values,string format)=>string.Join(" / ",values.Select(x=>x.ToString(format,System.Globalization.CultureInfo.InvariantCulture)));
        return $"Gamma  {RGB(p.Gamma,"0.00")}\n亮度  {RGB(p.Brightness,"0")}\n对比度  {RGB(p.Contrast,"0")}\nRGB 增益  {RGB(p.Gain,"0")}\n数字亮丽  {p.Vibrance?.ToString()??"不支持"}    色调  {p.Hue?.ToString()??"不支持"}";
    }
    void BindCurrentEffect(){
        if(queuedMonitor!=null)Debounced(null,EventArgs.Empty);
        if(Selected is not MonitorInfo m||!SameTopology()){StatusText="请先选择在线显示器。";return;}
        if(!Display.Usable(Display.Read(m.Device))){StatusText="该显示器的 LUT 不可读取，无法捕获当前效果。";return;}
        var snapshot=SnapshotEffect(m);
        Unregister();
        var w=new Window{Owner=this,Title="绑定当前色彩效果",Width=480,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,Background=Bg,Foreground=White,ResizeMode=ResizeMode.NoResize};
        var p=new StackPanel{Margin=new Thickness(24)};w.Content=p;
        p.Children.Add(T("绑定当前效果",23,true));
        p.Children.Add(T($"屏幕 {monitors.IndexOf(m)+1} · {m.Name} · {m.Device}",12,false,Muted));
        p.Children.Add(Card(T(EffectSummary(snapshot),14)));
        p.Children.Add(T("效果名称（可选）",13,true));var name=new TextBox{Text="",Padding=new Thickness(7),Margin=new Thickness(0,3,0,10)};p.Children.Add(name);
        p.Children.Add(T("快捷键",13,true));var key=new TextBox{IsReadOnly=true,Text="点击此处并按键",Padding=new Thickness(7),Margin=new Thickness(0,3,0,6)};p.Children.Add(key);
        p.Children.Add(T("支持 F1–F24 单键和 Ctrl / Alt / Shift / Win 组合。绑定固定到当前显示器，之后选择其他屏幕也不会改变目标。",12,false,Muted));
        key.PreviewKeyDown+=(_,e)=>{var k=e.Key==Key.System?e.SystemKey:e.Key;if(k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin){e.Handled=true;return;}var mod=Keyboard.Modifiers;var parts=new List<string>();if(mod.HasFlag(ModifierKeys.Control))parts.Add("Ctrl");if(mod.HasFlag(ModifierKeys.Alt))parts.Add("Alt");if(mod.HasFlag(ModifierKeys.Shift))parts.Add("Shift");if(mod.HasFlag(ModifierKeys.Windows))parts.Add("Win");parts.Add(k.ToString());key.Text=string.Join("+",parts);e.Handled=true;};
        var row=new WrapPanel{Margin=new Thickness(0,12,0,0)};p.Children.Add(row);
        row.Children.Add(Button("保存并绑定",()=>{
            if(!ParseKey(key.Text,out var mods,out var vk)){MessageBox.Show(w,"请按有效快捷键。");return;}
            var next=settings.EffectiveBindings().ToList();int i=next.FindIndex(x=>ParseKey(x.Key,out var em,out var ev)&&em==mods&&ev==vk);
            if(i>=0&&MessageBox.Show(w,$"替换已绑定的 {next[i].Key} 操作？","确认替换",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
            var b=new HotkeyBinding(key.Text,"Profile",m.Id,0,snapshot.Copy(),name.Text.Trim());
            if(i>=0)next[i]=b;else next.Add(b);
            if(!RegisterKeys(new Settings{Bindings=next})){MessageBox.Show(w,$"快捷键 {registrationError} 已占用或无效。","快捷键冲突");return;}
            var previous=settings.Bindings;settings.Bindings=next;
            try{settings.Save();StatusText=$"{b.Key} 已绑定屏幕 {monitors.IndexOf(m)+1} 的完整色彩效果。";w.DialogResult=true;}catch(Exception e){settings.Bindings=previous;Unregister();MessageBox.Show(w,e.Message);}
        }));
        row.Children.Add(Button("取消",()=>w.DialogResult=false));w.Loaded+=(_,_)=>key.Focus();
        w.ShowDialog();if(!RegisterKeys(settings))StatusText=$"快捷键 {registrationError} 未注册：请检查冲突。";
    }
    void SetupTray(){
        if(tray!=null)return;
        using var iconStream = Application.GetResourceStream(AppIconUri).Stream;
        trayIcon = new System.Drawing.Icon(iconStream, System.Windows.Forms.SystemInformation.SmallIconSize);
        tray=new System.Windows.Forms.NotifyIcon{Icon=trayIcon,Text="MultiGamma 多屏调色",Visible=true};
        var menu=new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("打开 MultiGamma",null,(_,_)=>Dispatcher.Invoke(ShowWindow));
        menu.Items.Add("恢复所有屏幕",null,(_,_)=>Dispatcher.Invoke(()=>{RestoreAll();Notify(StatusText);}));
        menu.Items.Add("快捷键设置",null,(_,_)=>Dispatcher.Invoke(()=>{ShowWindow();HotkeyDialog();}));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("退出（恢复原始色彩）",null,(_,_)=>Dispatcher.Invoke(()=>{exiting=true;Close();}));
        tray.ContextMenuStrip=menu;tray.DoubleClick+=(_,_)=>Dispatcher.Invoke(ShowWindow);
    }
    internal void ShowWindow(){
        if (view == null) BuildView();
        WindowState = WindowState.Normal;
        Show();
        Activate();
    }
    void HideToTray(){
        CancelPreview();
        SetupTray();
        Hide();
        ReleaseView();
    }
    void ReleaseView(){
        FocusManager.SetFocusedElement(this, null);
        view = null;
        Content = null;
    }
    static readonly (string Id,string Label)[] Actions=[
        ("Profile","捕获完整色彩效果"),
        ("BrightnessPreset","亮度预设（相对默认值）"),("BrightnessDelta","亮度增减（每次按键）"),
        ("GammaPreset","Gamma 预设"),("GammaDelta","Gamma 增减"),("ContrastPreset","对比度预设（相对默认值）"),("ContrastDelta","对比度增减"),
        ("Default","恢复目标屏幕默认"),("RestoreAll","恢复所有屏幕"),("Apply","应用当前配置"),("Next","切换显示器")];
    static string ActionLabel(HotkeyBinding b)=>b.Action switch{
        "Profile"=>string.IsNullOrWhiteSpace(b.Name)?"完整色彩效果":b.Name+" · 完整效果",
        "BrightnessPreset"=>$"亮度 {b.Value:+0;-0;0}（设为 {100+b.Value:0}）",
        "BrightnessDelta"=>$"亮度每次 {b.Value:+0;-0;0}",
        "GammaPreset"=>$"Gamma = {b.Value:0.00}",
        "GammaDelta"=>$"Gamma 每次 {b.Value:+0.00;-0.00;0}",
        "ContrastPreset"=>$"对比度 {b.Value:+0;-0;0}",
        "ContrastDelta"=>$"对比度每次 {b.Value:+0;-0;0}",
        _=>Actions.FirstOrDefault(a=>a.Id==b.Action).Label??b.Action};
    string TargetLabel(string target)=>target=="Selected"?"当前选中":target=="Primary"?"主屏":monitors.FirstOrDefault(x=>x.Id==target) is MonitorInfo m?$"{m.Name} · {m.Device}":"离线显示器";
    void HotkeyDialog(){
        Unregister();
        var w=new Window{Owner=this,Title="自定义快捷键",Width=800,Height=680,MinHeight=560,MinWidth=660,WindowStartupLocation=WindowStartupLocation.CenterOwner,Background=Bg,Foreground=White};
        var root=new DockPanel{Margin=new Thickness(22)};w.Content=root;
        var head=new StackPanel{Margin=new Thickness(0,0,0,12)};head.Children.Add(T("自定义快捷键",24,true));head.Children.Add(T("单按 F2、F4 等功能键，或输入组合键。已保存的快捷键在托盘后台同样有效。",12,false,Muted));DockPanel.SetDock(head,Dock.Top);root.Children.Add(head);
        var bindings=settings.EffectiveBindings().ToList();
        var bottom=new StackPanel{Margin=new Thickness(0,12,0,0)};
        var editor=new StackPanel();editor.Children.Add(T("添加 / 修改绑定",16,true));
        var fields=new Grid();for(int i=0;i<4;i++)fields.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(i==1?2:1,GridUnitType.Star)});
        var key=new TextBox{IsReadOnly=true,Text="点击后按键",Height=29,Margin=new Thickness(0,3,8,0),VerticalContentAlignment=VerticalAlignment.Center,ToolTip="在此按下 F4 或 Ctrl+Alt+F4 等"};
        key.PreviewKeyDown+=(_,e)=>{var k=e.Key==Key.System?e.SystemKey:e.Key;if(k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin){e.Handled=true;return;}var mod=Keyboard.Modifiers;var parts=new List<string>();if(mod.HasFlag(ModifierKeys.Control))parts.Add("Ctrl");if(mod.HasFlag(ModifierKeys.Alt))parts.Add("Alt");if(mod.HasFlag(ModifierKeys.Shift))parts.Add("Shift");if(mod.HasFlag(ModifierKeys.Windows))parts.Add("Win");parts.Add(k.ToString());key.Text=string.Join("+",parts);e.Handled=true;};
        var action=new ComboBox{Margin=new Thickness(0,3,8,0),Height=29,ItemsSource=Actions.Select(a=>a.Label).ToArray(),SelectedIndex=0};
        var targets=new List<(string Id,string Name)>{("Selected","当前选中"),("Primary","主屏")};targets.AddRange(monitors.Select(m=>(m.Id,$"屏幕 {monitors.IndexOf(m)+1} · {m.Device}")));
        var target=new ComboBox{Margin=new Thickness(0,3,8,0),Height=29,ItemsSource=targets.Select(t=>t.Name).ToArray(),SelectedIndex=0};var value=new TextBox{Text="40",Height=29,Margin=new Thickness(0,3,0,0),VerticalContentAlignment=VerticalAlignment.Center};
        foreach(var item in new (string,Control)[]{("快捷键",key),("操作",action),("屏幕",target),("数值",value)}.Select((x,i)=>(x,i))){var stack=new StackPanel();stack.Children.Add(T(item.x.Item1,11,false,Muted));stack.Children.Add(item.x.Item2);Grid.SetColumn(stack,item.i);fields.Children.Add(stack);}
        editor.Children.Add(fields);
        var hint=T("预设 +40：每次都设置亮度 140；增减 +5：每按一次增加 5。默认亮度是 100。",12,false,Muted);editor.Children.Add(hint);
        void Hint(){var a=Actions[Math.Max(0,action.SelectedIndex)].Id;value.IsEnabled=a.EndsWith("Preset")||a.EndsWith("Delta");target.IsEnabled=a!="RestoreAll"&&a!="Next"&&a!="Apply";hint.Text=a=="Profile"?"保存目标屏幕的全部调色参数。已有快照修改按键时保留原效果；重新捕获请使用主界面绑定当前效果。":a.StartsWith("Gamma")?"Gamma 预设范围 0.60–1.80；增减建议 0.05。":a.StartsWith("Contrast")?"对比度默认 100，预设偏移范围 -30 至 +30。":a.StartsWith("Brightness")?"亮度默认 100。预设 +40 设置为 140；增减 +5 每次增加 5；范围 40–160。":"该操作不需要数值。";}
        action.SelectionChanged+=(_,_)=>Hint();
        var listBox=new ListBox{Background=Panel,Foreground=White,BorderBrush=Line,FontSize=14};
        void RefreshRows(int index=-1){listBox.ItemsSource=null;listBox.ItemsSource=bindings.Select(b=>$"{b.Key,-21} → {ActionLabel(b)}  ·  {TargetLabel(b.Target)}").ToArray();if(index>=0&&index<bindings.Count)listBox.SelectedIndex=index;}
        listBox.SelectionChanged+=(_,_)=>{if(listBox.SelectedIndex<0)return;var b=bindings[listBox.SelectedIndex];key.Text=b.Key;action.SelectedIndex=Math.Max(0,Array.FindIndex(Actions,a=>a.Id==(b.Action=="Preview"?"Apply":b.Action)));target.SelectedIndex=Math.Max(0,targets.FindIndex(t=>t.Id==b.Target));value.Text=b.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);};
        var row=new WrapPanel{Margin=new Thickness(0,8,0,0)};editor.Children.Add(row);
        bool ReadBinding(bool preserveExisting,out HotkeyBinding binding){binding=new("", "", "",0);if(!ParseKey(key.Text,out _,out _)){MessageBox.Show(w,"请选择有效组合键或 F1–F24 单键。");return false;}
            var a=Actions[action.SelectedIndex].Id;double n=0;
            if(value.IsEnabled&&(!double.TryParse(value.Text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out n)||!double.IsFinite(n))){MessageBox.Show(w,"请输入有效数字。");return false;}
            if(a=="BrightnessPreset"&&Math.Abs(n)>60||a=="BrightnessDelta"&&(Math.Abs(n)>60||n==0)||a=="ContrastPreset"&&Math.Abs(n)>30||a=="ContrastDelta"&&(Math.Abs(n)>30||n==0)||a=="GammaPreset"&&(n<.6||n>1.8)||a=="GammaDelta"&&(Math.Abs(n)>1.2||n==0)){MessageBox.Show(w,"数值超出支持范围，请查看提示。");return false;}
            var chosen=targets[Math.Max(0,target.SelectedIndex)].Id;
            if(a=="Profile"){var m=ResolveTarget(chosen);if(m==null){MessageBox.Show(w,"请选择在线显示器。");return false;}var existing=preserveExisting&&listBox.SelectedIndex>=0?bindings[listBox.SelectedIndex]:null;var snapshot=existing?.Action=="Profile"&&existing.Target==m.Id&&existing.Profile?.Valid()==true?existing.Profile.Copy():SnapshotEffect(m);binding=new(key.Text,a,m.Id,0,snapshot,existing?.Action=="Profile"?existing.Name:null);return true;}
            binding=new(key.Text,a,chosen,n);return true;}
        row.Children.Add(Button("添加绑定",()=>{if(!ReadBinding(false,out var b))return;if(bindings.Any(x=>x.Key.Equals(b.Key,StringComparison.OrdinalIgnoreCase))){MessageBox.Show(w,"该按键已存在，请选择后修改。");return;}bindings.Add(b);RefreshRows(bindings.Count-1);}));
        row.Children.Add(Button("修改选中",()=>{var i=listBox.SelectedIndex;if(i<0||!ReadBinding(true,out var b))return;if(bindings.Where((_,j)=>j!=i).Any(x=>x.Key.Equals(b.Key,StringComparison.OrdinalIgnoreCase))){MessageBox.Show(w,"该按键已存在。");return;}bindings[i]=b;RefreshRows(i);}));
        row.Children.Add(Button("删除选中",()=>{var i=listBox.SelectedIndex;if(i>=0){bindings.RemoveAt(i);RefreshRows();}}));
        row.Children.Add(Button("示例 F2 / F4 / F5",()=>{foreach(var b in new HotkeyBinding[]{new("F4","BrightnessPreset","Selected",40),new("F2","Default","Selected",0),new("F5","BrightnessPreset","Selected",60)}){bindings.RemoveAll(x=>x.Key.Equals(b.Key,StringComparison.OrdinalIgnoreCase));bindings.Add(b);}RefreshRows();}));
        bottom.Children.Add(editor);var saveRow=new WrapPanel{Margin=new Thickness(0,12,0,0)};
        saveRow.Children.Add(Button("保存并启用",()=>{var test=new Settings{Bindings=bindings.ToList()};if(!RegisterKeys(test)){MessageBox.Show(w,$"快捷键 {registrationError} 已占用或无效。","快捷键冲突");return;}var old=settings.Bindings;settings.Bindings=test.Bindings;try{settings.Save();w.DialogResult=true;}catch(Exception e){settings.Bindings=old;Unregister();MessageBox.Show(w,e.Message);}}));
        saveRow.Children.Add(Button("取消",()=>w.DialogResult=false));bottom.Children.Add(saveRow);DockPanel.SetDock(bottom,Dock.Bottom);root.Children.Add(bottom);
        var center=new DockPanel();var listHead=new DockPanel();listHead.Children.Add(T("已绑定的快捷键",17,true));var clear=Button("清空",()=>{if(MessageBox.Show(w,"清空全部快捷键？保存后才生效。","确认",MessageBoxButton.YesNo)==MessageBoxResult.Yes){bindings.Clear();RefreshRows();}});clear.HorizontalAlignment=HorizontalAlignment.Right;listHead.Children.Add(clear);DockPanel.SetDock(listHead,Dock.Top);center.Children.Add(listHead);center.Children.Add(listBox);root.Children.Add(center);RefreshRows();Hint();
        w.ShowDialog();if(!RegisterKeys(settings))StatusText=$"快捷键 {registrationError} 未注册：请检查冲突。";
    }
}





