using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

internal sealed class ConversationApp
{
    private enum State { Connecting, Ready, Preparing, Listening, Stopping, Failed }
    private State state;
    private bool arabic, demo, paused, closing;
    private int pendingClears;
    private string error;
    private readonly Window window;
    private readonly ComboBox devices;
    private readonly StackPanel feed;
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly DispatcherTimer pacing = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
    private readonly List<Caption> history = new List<Caption>();
    private Caption displayed;
    private Process engine;

    private sealed class Caption
    {
        public int Segment;
        public string Arabic, English;
    }

    [STAThread]
    private static void Main()
    {
        var application = new Application();
        application.Run(new ConversationApp().window);
    }

    private T Find<T>(string name) where T : FrameworkElement
    {
        return (T)window.FindName(name);
    }

    private ConversationApp()
    {
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Conversation.xaml"))
            window = (Window)XamlReader.Load(stream);
        devices = Find<ComboBox>("Devices");
        feed = Find<StackPanel>("Feed");
        Find<Button>("Language").Click += delegate { arabic = !arabic; Refresh(); };
        Find<Button>("Run").Click += delegate {
            if (state == State.Ready) Start(false);
            else {
                state = State.Stopping;
                Send("stop");
                Refresh();
            }
        };
        Find<Button>("Demo").Click += delegate { Start(true); };
        Find<Button>("Clear").Click += delegate { Clear(); };
        Find<Button>("Pause").Click += delegate {
            paused = !paused;
            if (!paused) Render();
            Refresh();
        };
        Find<Slider>("Size").ValueChanged += delegate { FormatCards(); };
        Find<CheckBox>("Original").Click += delegate { FormatCards(); };
        devices.SelectionChanged += delegate { Refresh(); };
        pacing.Tick += delegate {
            pacing.Stop();
            if (!paused && history.Count > 0 && displayed != history[history.Count - 1]) {
                Render();
                pacing.Start();
            }
        };
        window.Loaded += delegate { Connect(); };
        window.Closed += delegate {
            closing = true;
            pacing.Stop();
            if (engine == null) return;
            try {
                if (!engine.HasExited) {
                    Send("exit");
                    if (!engine.WaitForExit(800)) engine.Kill();
                }
            } catch (InvalidOperationException) { }
            engine.Dispose();
        };
        Refresh();
    }

    private string Label(string en, string ar) { return arabic ? ar : en; }

    private void Refresh()
    {
        bool idle = state == State.Ready;
        bool active = state == State.Listening;
        window.FlowDirection = arabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        Find<TextBlock>("Heading").Text = Label("Arabic Live Translator", "المترجم الفوري");
        Find<Button>("Language").Content = Label("العربية", "English");
        Find<TextBlock>("Conversation").Text = Label("Conversation", "المحادثة");
        Find<TextBlock>("Direction").Text = Label("Translation", "الترجمة");
        Find<TextBlock>("InputLabel").Text = Label("Microphone", "الميكروفون");
        Find<TextBlock>("SizeLabel").Text = Label("Arabic text size", "حجم النص العربي");
        Find<CheckBox>("Original").Content = Label("Show original English", "عرض النص الإنجليزي");
        Find<TextBlock>("Hint").Text = Label("Start listening or try the silent demo.",
                                            "ابدأ الاستماع أو جرّب العرض الصامت.");
        var run = Find<Button>("Run");
        run.Content = active || state == State.Preparing ? Label("Stop", "إيقاف") : Label("Start listening", "بدء الاستماع");
        run.Background = BrushFor(active || state == State.Preparing ? "#B23949" : "#315FD1");
        run.IsEnabled = (idle && devices.SelectedItem != null) || active || state == State.Preparing;
        devices.IsEnabled = idle;
        var pause = Find<Button>("Pause");
        pause.Content = paused ? Label("Resume", "متابعة") : Label("Pause", "تجميد");
        pause.IsEnabled = active || paused;
        Find<Button>("Clear").Content = Label("Clear", "مسح");
        Find<Button>("Demo").Content = Label("Try silent demo", "تجربة صامتة");
        Find<Button>("Demo").IsEnabled = idle;
        string status = Label("Connecting…", "جارٍ الاتصال…");
        if (idle) status = devices.Items.Count == 0 ? Label("No microphone found", "لا يوجد ميكروفون")
                                                  : Label("Ready · Offline", "جاهز · دون إنترنت");
        if (state == State.Preparing) status = Label("Loading local models…", "جارٍ تحميل النماذج…");
        if (state == State.Stopping) status = Label("Stopping…", "جارٍ الإيقاف…");
        if (active) status = demo ? Label("Silent demo", "عرض صامت") : Label("Listening", "جارٍ الاستماع");
        if (paused) status += Label(" · Captions paused", " · النص مجمّد");
        Find<TextBlock>("Status").Text = error ?? status;
    }

    private async void Connect()
    {
        var root = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        string python;
        try {
            python = await System.Threading.Tasks.Task.Run(() => PortableSetup.Prepare(message =>
                window.Dispatcher.BeginInvoke(new Action(delegate {
                    Find<TextBlock>("Status").Text = message;
                }))));
        } catch (Exception problem) {
            if (closing) return;
            state = State.Failed;
            error = "Setup failed. " + problem.GetBaseException().Message + " Reopen to retry.";
            Refresh();
            return;
        }
        if (closing) return;
        var info = new ProcessStartInfo(python, "-I -B -u captions.py") {
            WorkingDirectory = PortableSetup.WorkingDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.EnvironmentVariables["TEMP"] = info.EnvironmentVariables["TMP"] = Path.Combine(root, "temp");
        engine = new Process { StartInfo = info, EnableRaisingEvents = true };
        engine.OutputDataReceived += delegate(object sender, DataReceivedEventArgs args) {
            if (args.Data != null) window.Dispatcher.BeginInvoke(new Action(delegate {
                if (!closing) Receive(args.Data);
            }));
        };
        engine.ErrorDataReceived += delegate { };
        engine.Exited += delegate { window.Dispatcher.BeginInvoke(new Action(Failed)); };
        try {
            engine.Start();
            engine.BeginOutputReadLine();
            engine.BeginErrorReadLine();
        } catch (System.ComponentModel.Win32Exception) { Failed(); }
    }

    private void Failed()
    {
        if (closing) return;
        state = State.Failed;
        error = Label("Engine unavailable. Reopen the app.", "تعذر تشغيل المحرك. أعد فتح التطبيق.");
        Refresh();
    }

    private void Send(string action, int device = -1)
    {
        if (state == State.Failed) return;
        try { engine.StandardInput.WriteLine(json.Serialize(new { action = action, device = device })); }
        catch (IOException) { Failed(); }
        catch (InvalidOperationException) { Failed(); }
    }

    private void Start(bool useDemo)
    {
        demo = useDemo;
        paused = false;
        error = null;
        state = State.Preparing;
        Clear();
        Send(demo ? "demo" : "start", demo ? -1 : (int)devices.SelectedValue);
        Refresh();
    }

    private void Clear()
    {
        pacing.Stop();
        history.Clear();
        Render();
        pendingClears++;
        Send("clear");
    }

    private void Receive(string line)
    {
        Dictionary<string, object> msg;
        try { msg = json.Deserialize<Dictionary<string, object>>(line); }
        catch (ArgumentException) { return; }
        if (msg == null || !msg.ContainsKey("event")) return;
        switch ((string)msg["event"]) {
            case "devices":
                devices.Items.Clear();
                foreach (Dictionary<string, object> item in (IEnumerable)msg["devices"])
                    devices.Items.Add(new { Id = (int)item["id"], Name = (string)item["name"] });
                devices.SelectedValue = msg["default"];
                if (devices.SelectedIndex < 0 && devices.Items.Count > 0) devices.SelectedIndex = 0;
                state = State.Ready;
                break;
            case "listening":
                if (state == State.Preparing) state = State.Listening;
                break;
            case "cleared":
                pendingClears--;
                return;
            case "caption":
                if (pendingClears > 0 || state != State.Listening) return;
                var caption = new Caption { Segment = (int)msg["segment"], Arabic = (string)msg["arabic"],
                                            English = (string)msg["english"] };
                if (history.Count > 0 && history[history.Count - 1].Segment == caption.Segment)
                    history[history.Count - 1] = caption;
                else history.Add(caption);
                if (history.Count > 12) history.RemoveAt(0);
                if (!paused && !pacing.IsEnabled) {
                    Render();
                    pacing.Start();
                }
                return;
            case "error":
                error = (string)msg["message"];
                break;
            case "stopped":
                state = State.Ready;
                pacing.Stop();
                if (!paused) Render();
                break;
        }
        Refresh();
    }

    private static Brush BrushFor(string color)
    {
        return (Brush)new BrushConverter().ConvertFromString(color);
    }

    private void Render()
    {
        displayed = history.Count == 0 ? null : history[history.Count - 1];
        feed.Children.Clear();
        Find<StackPanel>("Empty").Visibility = history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (Caption pair in history) {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = pair.Arabic, FlowDirection = FlowDirection.RightToLeft,
                TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
            text.Children.Add(new TextBlock { Text = pair.English, FlowDirection = FlowDirection.LeftToRight,
                TextWrapping = TextWrapping.Wrap, FontSize = 18, Margin = new Thickness(0, 8, 0, 0),
                Foreground = BrushFor("#CAD6EB") });
            feed.Children.Add(new Border { Child = text, Padding = new Thickness(18, 12, 18, 15),
                Background = BrushFor(pair == displayed ? "#19403F" : "#252F46"),
                CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 0, 12) });
        }
        FormatCards();
        Find<ScrollViewer>("Scroll").ScrollToEnd();
    }

    private void FormatCards()
    {
        foreach (Border card in feed.Children) {
            var lines = ((StackPanel)card.Child).Children;
            ((TextBlock)lines[0]).FontSize = Find<Slider>("Size").Value;
            lines[1].Visibility = Find<CheckBox>("Original").IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
