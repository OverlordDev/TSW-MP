// Transparent WPF chat for TSW. Only register F6 while the game is foreground.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

sealed class ChatView : StackPanel {
    const int Limit=180, MaxMessages=100;
    static readonly Brush Plain=Ink(0xfff5f5f5), SystemText=Ink(0xc7dcdcdc);
    static readonly Brush Peer=Ink(0xff9fe2a8), ActionText=Ink(0xffd6a4ff);
    static readonly Brush Stamp=Ink(0x7affffff), Radio=Ink(0xff8fd3ff), Sub=Ink(0x94ffffff);
    static readonly Brush RadioText=Ink(0xffe6f4ff), Warning=Ink(0xffffcf89);
    static Brush Ink(uint argb) {
        var b=new SolidColorBrush(Color.FromArgb((byte)(argb>>24),(byte)(argb>>16),(byte)(argb>>8),(byte)argb));
        b.Freeze();
        return b;
    }
    static DropShadowEffect Shadow(double radius,double offset,double opacity) {
        var e=new DropShadowEffect{Color=Colors.Black,BlurRadius=radius,Direction=270,ShadowDepth=offset,Opacity=opacity};
        e.Freeze();
        return e;
    }
    // Avoid the OS theme's hover/focus chrome and hard-coded text padding.
    static void Bare(TextBoxBase box) {
        var host=new FrameworkElementFactory(typeof(ScrollViewer),"PART_ContentHost");
        host.SetValue(ScrollViewer.FocusableProperty,false);
        box.Template=new ControlTemplate(box.GetType()){VisualTree=host};
        box.BorderThickness=new Thickness(0);
        box.FocusVisualStyle=null;
        box.Background=Brushes.Transparent;
        box.Padding=new Thickness(0);
        box.VerticalScrollBarVisibility=ScrollBarVisibility.Hidden;
        box.HorizontalScrollBarVisibility=ScrollBarVisibility.Hidden;
        box.AcceptsTab=false;
        box.AllowDrop=false;
    }
    readonly FlowDocument doc=new FlowDocument();
    readonly RichTextBox lines;
    readonly Border backdrop=new Border(), input=new Border();
    readonly TextBox field=new TextBox();
    readonly TextBlock prompt=new TextBlock(), counter=new TextBlock();
    readonly List<string> history=new List<string>();
    int index=-1;
    uint self;
    string draft="";
    Run room;
    public bool Open {get;private set;}
    public bool Following {get;private set;}

    public ChatView() {
        Width=440;
        HorizontalAlignment=HorizontalAlignment.Left;
        VerticalAlignment=VerticalAlignment.Top;
        TextOptions.SetTextRenderingMode(this,TextRenderingMode.Grayscale);
        TextOptions.SetTextFormattingMode(this,TextFormattingMode.Ideal);
        TextElement.SetFontFamily(this,new FontFamily("Segoe UI"));
        TextElement.SetFontSize(this,13);
        TextElement.SetForeground(this,Plain);
        doc.PagePadding=new Thickness(0);
        doc.FontFamily=new FontFamily("Segoe UI");
        doc.FontSize=13;
        doc.FontWeight=FontWeights.Medium;
        doc.Foreground=Plain;
        doc.LineHeight=17.55;
        doc.LineStackingStrategy=LineStackingStrategy.BlockLineHeight;
        lines=new RichTextBox(doc){IsReadOnly=true,IsUndoEnabled=false,IsTabStop=false,
            HorizontalContentAlignment=HorizontalAlignment.Stretch, MaxHeight=212};
        Bare(lines);
        lines.HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;
        lines.Effect=Shadow(2,1,.92);
        // Shadow only the glyphs. The translucent ramp is underneath both shadows.
        var shadow=new Border{Child=lines,Effect=Shadow(6,0,.55)};
        var ramp=new LinearGradientBrush{StartPoint=new Point(0,0),EndPoint=new Point(1,0)};
        ramp.GradientStops.Add(new GradientStop(Color.FromArgb(128,0,0,0),0));
        ramp.GradientStops.Add(new GradientStop(Color.FromArgb(77,0,0,0),.76));
        ramp.GradientStops.Add(new GradientStop(Color.FromArgb(0,0,0,0),1));
        ramp.Freeze();
        backdrop.Background=ramp;
        backdrop.Visibility=Visibility.Hidden;
        var region=new Grid{MaxHeight=220};
        region.Children.Add(backdrop);
        // RichTextBox already reserves four pixels per side for the caret.
        region.Children.Add(new Border{Padding=new Thickness(4),Child=shadow});
        Children.Add(region);

        input.Margin=new Thickness(0,6,0,0);
        input.Height=32;
        input.Padding=new Thickness(10,0,10,0);
        input.Background=Ink(0x9e000000);
        input.BorderBrush=Ink(0x24ffffff);
        input.BorderThickness=new Thickness(1);
        input.CornerRadius=new CornerRadius(2);
        input.Visibility=Visibility.Collapsed;
        var grid=new DockPanel{VerticalAlignment=VerticalAlignment.Center};
        counter.FontFamily=new FontFamily("Consolas");
        counter.FontSize=11;
        counter.Foreground=Ink(0x61ffffff);
        counter.VerticalAlignment=VerticalAlignment.Center;
        counter.Margin=new Thickness(6,0,0,0);
        DockPanel.SetDock(counter,Dock.Right);
        grid.Children.Add(counter);
        var box=new Grid();
        prompt.Text="Type a message... (/me, /r)";
        prompt.Foreground=Ink(0x5cffffff);
        prompt.VerticalAlignment=VerticalAlignment.Center;
        prompt.IsHitTestVisible=false;
        box.Children.Add(prompt);
        Bare(field);
        field.Foreground=field.CaretBrush=Ink(0xfff8f8f8);
        field.FontSize=13;
        field.VerticalAlignment=VerticalAlignment.Center;
        field.MaxLength=Limit;
        field.AcceptsReturn=false;
        field.TextChanged+=delegate{UpdateCounter();};
        box.Children.Add(field);
        grid.Children.Add(box);
        input.Child=grid;
        Children.Add(input);
        UpdateCounter();
        Following=true;
        Loaded+=delegate{if(Following)Bottom();};
        // FlowDocument may finish measuring long histories over several passes.
        lines.AddHandler(ScrollViewer.ScrollChangedEvent,new ScrollChangedEventHandler(
            delegate(object sender,ScrollChangedEventArgs e) {
                if(Following && e.ExtentHeightChange!=0 && e.ExtentHeight>e.VerticalOffset+e.ViewportHeight+0.5)
                    Bottom();
            }));
        lines.PreviewMouseWheel+=delegate(object sender,MouseWheelEventArgs e) {
            Scroll(e.Delta>0?-55:55);
            e.Handled=true;
        };
    }
    void UpdateCounter() {
        counter.Text=field.Text.Length+"/"+Limit;
        prompt.Visibility=field.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
    }
    public void Scroll(double delta) {
        double end=Math.Max(0,lines.ExtentHeight-lines.ViewportHeight);
        double pos=Math.Min(end,Math.Max(0,lines.VerticalOffset+delta));
        Following=pos>=end-1;
        lines.ScrollToVerticalOffset(pos);
    }
    bool scrollQueued;
    public void Bottom() {
        Following=true;
        if(scrollQueued)return;
        scrollQueued=true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(delegate {
            scrollQueued=false;
            if(!Following)return;
            UpdateLayout();
            lines.ScrollToVerticalOffset(lines.ExtentHeight);
            lines.UpdateLayout();
        }));
    }
    public void Toggle(bool value) {
        Open=value;
        input.Visibility=value?Visibility.Visible:Visibility.Collapsed;
        backdrop.Visibility=value?Visibility.Visible:Visibility.Hidden;
        index=-1;
        draft="";
        lines.IsHitTestVisible=value;
        if(!value) {
            lines.Selection.Select(doc.ContentEnd,doc.ContentEnd);
            field.Clear();
        }
        Bottom();
    }
    public void FocusInput() {field.Focus();Keyboard.Focus(field);}
    public string Submit() {
        string s=field.Text.Trim();
        if(s.Length>0) {
            if(history.Count>=MaxMessages)history.RemoveAt(0);
            history.Add(s);
        }
        field.Clear();
        index=-1;draft="";
        return s;
    }
    public void Recall(int direction) {
        if(history.Count==0 || (index<0 && direction>0))return;
        if(index<0){draft=field.Text;index=history.Count;}
        index=Math.Max(0,index+direction);
        if(index>=history.Count)index=-1;
        field.Text=index<0?draft:history[index];
        field.CaretIndex=field.Text.Length;
        FocusInput();
    }
    static Run Part(string s, Brush ink, bool bold=false) {
        return new Run(s){Foreground=ink,FontWeight=bold?FontWeights.Bold:FontWeights.Medium};
    }
    public void Add(string kind,string name,string text,string tag="",bool mine=false,string when=null) {
        var p=new Paragraph{Margin=new Thickness(0,doc.Blocks.Count>0?2:0,0,0)};
        var ts=Part((when??DateTime.Now.ToString("HH:mm",CultureInfo.InvariantCulture))+"\u2002",Stamp);
        ts.FontWeight=FontWeights.Normal;
        Typography.SetNumeralAlignment(ts,FontNumeralAlignment.Tabular);
        p.Inlines.Add(ts);
        switch(kind) {
        case "M":
            p.Inlines.Add(Part(name+":",mine?Plain:Peer,true));
            p.Inlines.Add(Part(" "+text,Plain));break;
        case "R":
            p.Inlines.Add(Part("[R] ",Radio));
            p.Inlines.Add(Part(name,Plain,true));
            if(tag.Length!=0)p.Inlines.Add(Part(" ("+tag+")",Sub));
            p.Inlines.Add(Part(": "+text,RadioText));break;
        case "A":p.Inlines.Add(Part("* "+name+" "+text,ActionText));break;
        case "S":room=Part(text,SystemText);p.Inlines.Add(room);break;
        default:p.Inlines.Add(Part(text,kind=="warn"?Warning:SystemText));break;
        }
        doc.Blocks.Add(p);
        if(doc.Blocks.Count>MaxMessages) {
            var first=doc.Blocks.FirstBlock;
            if(room!=null && room.Parent==first)room=null;
            doc.Blocks.Remove(first);
            doc.Blocks.FirstBlock.Margin=new Thickness(0);
        }
        if(Following)Bottom();
    }
    static string Decode(string s) {return Encoding.UTF8.GetString(Convert.FromBase64String(s));}
    public void Accept(string line) {
        string[] p=line.Split('\t');
        try {
            switch(p[0]) {
            case "S":
                self=uint.Parse(p[3]);
                if(self!=0) {
                    string label=Decode(p[4])+" · "+p[1]+"/"+p[2];
                    if(room==null)Add("S","",label);
                    else room.Text=label;
                } else if(room!=null)room.Text=Decode(p[4])+" · offline";
                break;
            case "N":Add(p[1],"",Decode(p[2]));break;
            case "J":Add("info","",Decode(p[2])+(p[3]=="1"?" joined":" left"));break;
            case "A":case "R":case "M":
                Add(p[0],Decode(p[2]),Decode(p[3]),p.Length>4?Decode(p[4]):"",uint.Parse(p[1])==self);
                break;
            }
        } catch(FormatException){} catch(IndexOutOfRangeException){} catch(OverflowException){}
    }

    // Standalone render of the reference examples. Never used on a live connection.
    public static void Preview(string path,bool open) {
        var view=new ChatView();
        view.Toggle(open);
        view.Add("S","","Rhein-Ruhr Osten · 3/8",when:"02:41");
        view.Add("info","","max joined",when:"02:42");
        view.Add("R","max","Leaving Oberbarmen at 120 km/h","BR 422",when:"02:42");
        view.Add("info","","Switch #3A6BE9 → 0 (READY 2/2)",when:"02:43");
        view.Add("M","player","Hi",mine:true,when:"02:43");
        view.Add("M","max","Copy, platform 3 is clear",when:"02:44");
        view.Add("A","player","turns on the headlights and releases the brakes",when:"02:44");
        view.Save(path);
    }
    void Save(string path) {
        Measure(new Size(Width,258));
        Arrange(new Rect(0,0,Width,DesiredSize.Height));
        UpdateLayout();
        Dispatcher.Invoke(DispatcherPriority.ContextIdle,new Action(delegate{}));
        UpdateLayout();
        int h=(int)Math.Ceiling(ActualHeight);
        var bmp=new RenderTargetBitmap((int)Width,h,96,96,PixelFormats.Pbgra32);
        bmp.Render(this);
        var enc=new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using(var stream=File.Create(path))enc.Save(stream);
    }
    // The name over another player in the game: a picture with a clear background.
    public static void Nick(string path,string name) {
        var face=new Typeface(new FontFamily("Segoe UI"),FontStyles.Normal,FontWeights.SemiBold,FontStretches.Normal);
        var text=new FormattedText(name,CultureInfo.InvariantCulture,FlowDirection.LeftToRight,face,56,Brushes.White);
        text.MaxLineCount=1;text.MaxTextWidth=1400;text.Trimming=TextTrimming.CharacterEllipsis;
        int w=(int)Math.Ceiling(text.Width)+56,h=88;
        var visual=new DrawingVisual();
        using(var dc=visual.RenderOpen()) {
            var back=new SolidColorBrush(Color.FromArgb(205,12,14,16));
            dc.DrawRoundedRectangle(back,null,new Rect(0,0,w,h),20,20);
            dc.DrawText(text,new Point(28,(h-text.Height)/2));
        }
        var bmp=new RenderTargetBitmap(w,h,96,96,PixelFormats.Pbgra32);
        bmp.Render(visual);
        var enc=new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using(var stream=File.Create(path))enc.Save(stream);
    }
    public static void Check(string path) {
        var v=new ChatView();
        v.Toggle(true);
        v.Accept("S\t1\t8\t1\tT3N0ZW4=\tYQ==");
        v.Accept("N\tinfo\t0KLQtdGB0YI=");
        v.Accept("M\t1\tYQ==\taGk=");
        v.Accept("A\t2\tYg==\taGk=");
        v.Accept("R\t2\tYg==\taGk=\tQlIgMTQ2");
        string content=new TextRange(v.doc.ContentStart,v.doc.ContentEnd).Text;
        if(!content.Contains("Osten · 1/8") || !content.Contains("* b hi") ||
            !content.Contains("[R] b (BR 146): hi") || !content.Contains("a: hi"))
            throw new Exception("pipe input");
        for(int n=0;n<104;n++)v.Add("M","Тест",n+" "+new string('Ж',150));
        if(v.doc.Blocks.Count!=MaxMessages)throw new Exception("history");
        v.field.Text="первое";v.Submit();
        v.field.Text="/r второе";v.Submit();
        v.field.Text="черновик";v.Recall(-1);
        if(v.field.Text!="/r второе" || v.counter.Text!="9/180")throw new Exception("recall");
        v.Recall(-1);v.Recall(1);v.Recall(1);
        if(v.field.Text!="черновик")throw new Exception("draft");
        v.field.Text=new string('Я',180);
        v.Save(path);
        if(v.ActualHeight>258 || v.lines.ExtentHeight<=v.lines.ViewportHeight ||
            Math.Abs(v.lines.VerticalOffset+v.lines.ViewportHeight-v.lines.ExtentHeight)>1 ||
            v.counter.Text!="180/180")throw new Exception("layout: "+v.ActualHeight+"; "+v.lines.ExtentHeight+"; "+v.lines.ViewportHeight+"; "+v.lines.VerticalOffset+"; "+v.counter.Text);
        double before=v.lines.VerticalOffset;
        v.Scroll(-90);v.UpdateLayout();
        if(v.lines.VerticalOffset>=before || v.Following)throw new Exception("scroll");
        v.Toggle(false);
        if(v.field.Text.Length!=0 || v.input.IsVisible)throw new Exception("close");
    }
}

sealed class ChatHud : Window {
    [StructLayout(LayoutKind.Sequential)] struct Box { public int x,y,w,h; }
    [StructLayout(LayoutKind.Sequential)] struct XY { public int x,y; }
    [DllImport("user32")] static extern bool SetProcessDPIAware();
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32")] static extern bool GetClientRect(IntPtr hwnd,out Box rect);
    [DllImport("user32")] static extern bool ClientToScreen(IntPtr hwnd,ref XY point);
    [DllImport("user32")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    [DllImport("user32")] static extern bool RegisterHotKey(IntPtr hwnd,int id,uint mod,uint key);
    [DllImport("user32")] static extern bool UnregisterHotKey(IntPtr hwnd,int id);
    [DllImport("user32")] static extern int GetWindowLong(IntPtr hwnd,int index);
    [DllImport("user32")] static extern int SetWindowLong(IntPtr hwnd,int index,int value);

    const int ExStyle=-20, ToolWindow=0x80, Passthrough=0x20|0x08000000;
    static StreamWriter output;
    readonly ChatView view=new ChatView();
    readonly DispatcherTimer timer=new DispatcherTimer();
    readonly Stopwatch watch=Stopwatch.StartNew();
    IntPtr handle,game,last;
    bool registered,failed,gameActive;
    long retry;
    static void Send(string line) {
        if(output==null)return;
        try {output.WriteLine(line);} catch(IOException){}
    }
    ChatHud() {
        Title="TSW | Chat";
        WindowStyle=WindowStyle.None;
        ResizeMode=ResizeMode.NoResize;
        ShowActivated=false;
        ShowInTaskbar=false;
        Topmost=true;
        AllowsTransparency=true;
        Background=Brushes.Transparent;
        Width=440;Height=258;
        Content=view;
        view.Toggle(false);
        PreviewKeyDown+=Keys;
        timer.Interval=TimeSpan.FromMilliseconds(80);
        timer.Tick+=delegate {
            try {TickHud();} catch(Exception e){Send("hud error "+e.GetType().Name);Close();}
        };
        Closed+=delegate {timer.Stop();KeyActive(false);};
    }
    void Read() {
        try {
            using(var reader=new StreamReader(Console.OpenStandardInput(),Encoding.ASCII)) {
                string line;
                while((line=reader.ReadLine())!=null)
                    Dispatcher.BeginInvoke(new Action<string>(view.Accept),line);
            }
        } catch(IOException){} catch(InvalidOperationException){}
        if(!Dispatcher.HasShutdownStarted)Dispatcher.BeginInvoke(new Action(Close));
    }
    void Start() {
        handle=new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(handle).AddHook(Hook);
        Interactive(false);
        Send("hud ready");
        new Thread(Read){IsBackground=true}.Start();
        timer.Start();
    }
    void Interactive(bool on) {
        int flags=GetWindowLong(handle,ExStyle)|ToolWindow;
        SetWindowLong(handle,ExStyle,on?flags&~Passthrough:flags|Passthrough);
    }
    static bool IsGame(IntPtr window) {
        if(window==IntPtr.Zero)return false;
        uint pid;GetWindowThreadProcessId(window,out pid);
        try {
            using(Process app=Process.GetProcessById((int)pid))
                return app.ProcessName.Equals("TrainSimWorld",StringComparison.OrdinalIgnoreCase)
                    && app.MainWindowHandle==window;
        } catch(ArgumentException){return false;} catch(InvalidOperationException){return false;}
          catch(System.ComponentModel.Win32Exception){return false;}
    }
    void KeyActive(bool on) {
        if(!on && registered){UnregisterHotKey(handle,6);registered=false;}
        if(on && !registered && watch.ElapsedMilliseconds>=retry) {
            registered=RegisterHotKey(handle,6,0x4000,0x75);
            retry=registered?0:watch.ElapsedMilliseconds+2000;
            if(!registered && !failed){
                Send("hud F6 unavailable");view.Add("warn","","Another app is using F6");
            }
            failed=!registered;
        }
    }
    void TickHud() {
        IntPtr active=GetForegroundWindow();
        bool typing=view.Open && active==handle;
        if(!typing && active!=last) {
            gameActive=IsGame(active);last=active;
            if(gameActive)game=active;
        }
        Box r;XY origin=new XY();
        if((!typing && !gameActive) || game==IntPtr.Zero || IsIconic(game) ||
            !GetClientRect(game,out r) || r.w<400 || r.h<300 || !ClientToScreen(game,ref origin)) {
            KeyActive(false);
            if(view.Open)CloseInput(false,false);
            if(IsVisible)Hide();
            return;
        }
        if(view.Open && !typing)CloseInput(false,false);
        var m=HwndSource.FromHwnd(handle).CompositionTarget.TransformFromDevice;
        double width=Math.Min(440,r.w*m.M11-40);
        Left=origin.x*m.M11+20;Top=origin.y*m.M22+20;
        if(Width!=width)Width=view.Width=width;
        if(!IsVisible) {
            Show();Interactive(false);
            Send("hud game visible "+r.w+"x"+r.h);
        }
        KeyActive(!view.Open);
    }
    IntPtr Hook(IntPtr hwnd,int msg,IntPtr wp,IntPtr lp,ref bool handled) {
        if(msg==0x312 && wp.ToInt32()==6) {
            handled=true;
            if(!view.Open && IsVisible && GetForegroundWindow()==game && IsGame(game)) {
                KeyActive(false);Interactive(true);
                view.Toggle(true);
                SetForegroundWindow(handle);
                Activate();
                view.FocusInput();
                if(GetForegroundWindow()==handle)Send("hud chat opened");
                else {Send("hud focus unavailable");CloseInput(false,false);}
            }
        }
        return IntPtr.Zero;
    }
    void Keys(object sender,KeyEventArgs e) {
        if(!view.Open)return;
        e.Handled=true;
        switch(e.Key) {
        case Key.PageUp:view.Scroll(-90);break;
        case Key.PageDown:view.Scroll(90);break;
        case Key.Up:view.Recall(-1);break;
        case Key.Down:view.Recall(1);break;
        case Key.Escape:case Key.F6:case Key.Enter:
            if(!e.IsRepeat)CloseInput(e.Key==Key.Enter,true);break;
        default:e.Handled=false;break;
        }
    }
    void CloseInput(bool submit,bool back) {
        string s=submit?view.Submit():"";
        view.Toggle(false);
        if(s.Length!=0)Send("send\t"+Convert.ToBase64String(Encoding.UTF8.GetBytes(s)));
        if(back && GetForegroundWindow()==handle && IsGame(game))SetForegroundWindow(game);
        Interactive(false);
        last=IntPtr.Zero;gameActive=false;
    }
    [STAThread] public static int Main(string[] args) {
        SetProcessDPIAware();
        try {
            if(args.Length==3 && args[0]=="--nick") {
                ChatView.Nick(args[1],Encoding.UTF8.GetString(Convert.FromBase64String(args[2])));return 0;}
            if(args.Length==2 && args[0]=="--self-test"){ChatView.Check(args[1]);return 0;}
            if(args.Length==2 && (args[0]=="--preview" || args[0]=="--preview-closed")) {
                ChatView.Preview(args[1],args[0]=="--preview");return 0;
            }
            output=new StreamWriter(Console.OpenStandardOutput(),Encoding.ASCII){AutoFlush=true};
            var app=new Application{ShutdownMode=ShutdownMode.OnMainWindowClose};
            var window=new ChatHud();
            app.MainWindow=window;
            window.Start();
            return app.Run();
        } catch(Exception e) {
            if(output!=null)Send("hud error "+e.GetType().Name+" "+e.Message);
            else using(var err=new StreamWriter(Console.OpenStandardError()))err.WriteLine(e);
            return 1;
        }
    }
}
