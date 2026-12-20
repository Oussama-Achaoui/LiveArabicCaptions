using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class CaptionWindow : Form
{
    private const int CaptionIntervalMs = 2200;
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly ComboBox microphones = new ComboBox();
    private readonly Button start = new Button();
    private readonly Button stop = new Button();
    private readonly Button pause = new Button();
    private readonly Button clear = new Button();
    private readonly Button refresh = new Button();
    private readonly Label status = new Label();
    private readonly RichTextBox arabic = CaptionBox(true, 39, Color.FromArgb(246, 250, 253));
    private readonly RichTextBox english = CaptionBox(false, 21, Color.FromArgb(194, 212, 226));
    private readonly RichTextBox previousArabic = CaptionBox(true, 26, Color.FromArgb(220, 235, 243));
    private readonly RichTextBox previousEnglish = CaptionBox(false, 16, Color.FromArgb(194, 212, 226));
    private readonly Timer captionTimer = new Timer();
    private readonly Stopwatch captionAge = new Stopwatch();
    private Caption latest;
    private Caption previous;
    private Process engine;
    private bool acceptingCaptions;
    private bool displayPaused;
    private bool clearPending;
    private bool closing;
    private string lastError;

    [STAThread]
    private static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new CaptionWindow());
    }

    private CaptionWindow()
    {
        Text = "Live Arabic Captions";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1040, 680);
        MinimumSize = new Size(630, 550);
        BackColor = Color.FromArgb(13, 24, 36);
        ForeColor = Color.FromArgb(235, 243, 250);
        Font = new Font("Segoe UI", 11);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1,
                                            RowCount = 5, Padding = new Padding(21, 16, 21, 15) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 48));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 22));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var controls = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                                              Padding = new Padding(0, 0, 0, 9) };
        controls.Controls.Add(new Label { Text = "Microphone", AutoSize = true,
                                          Margin = new Padding(0, 9, 6, 0) });
        microphones.DropDownStyle = ComboBoxStyle.DropDownList;
        microphones.Width = 300;
        microphones.Margin = new Padding(0, 6, 8, 4);
        microphones.AccessibleName = "Microphone";
        microphones.SelectedIndexChanged += delegate {
            start.Enabled = microphones.Enabled && microphones.SelectedItem != null && !stop.Enabled;
        };
        controls.Controls.Add(microphones);
        AddButton(controls, refresh, "Refresh", delegate { Send("refresh"); });
        AddButton(controls, start, "Start", StartListening);
        AddButton(controls, stop, "Stop", StopListening);
        AddButton(controls, pause, "Pause captions", TogglePause);
        AddButton(controls, clear, "Clear", ClearCaptions);
        start.BackColor = Color.FromArgb(25, 114, 128);

        arabic.AccessibleName = "Arabic caption";
        english.AccessibleName = "English transcription";
        previousArabic.AccessibleName = "Previous Arabic caption";
        previousEnglish.AccessibleName = "Previous English transcription";
        layout.Controls.Add(controls, 0, 0);
        layout.Controls.Add(CaptionPanel(arabic, "العربية", true), 0, 1);
        layout.Controls.Add(CaptionPanel(english, "English", false), 0, 2);
        layout.Controls.Add(PreviousPanel(), 0, 3);
        status.Text = "Loading microphone list…";
        status.ForeColor = Color.FromArgb(167, 200, 216);
        status.AutoSize = true;
        status.Margin = new Padding(0, 10, 0, 0);
        layout.Controls.Add(status, 0, 4);
        Controls.Add(layout);

        start.Enabled = stop.Enabled = pause.Enabled = refresh.Enabled = microphones.Enabled = false;
        captionTimer.Tick += delegate { ShowCaptions(); };
        Shown += delegate { StartEngine(); };
        FormClosing += delegate {
            closing = true;
            captionTimer.Dispose();
            if (engine != null) {
                try {
                    if (!engine.HasExited) {
                        engine.StandardInput.WriteLine("{\"action\":\"exit\"}");
                        if (!engine.WaitForExit(600)) engine.Kill();
                    }
                } catch (InvalidOperationException) { }
                catch (IOException) { }
                engine.Dispose();
            }
        };
    }

    private Control PreviousPanel()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
                                           Padding = new Padding(17, 6, 17, 5),
                                           Margin = new Padding(0, 0, 0, 4),
                                           BackColor = previousArabic.BackColor };
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 61));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 39));
        panel.Controls.Add(new Label { Text = "Previous caption", Dock = DockStyle.Fill,
                                       ForeColor = Color.FromArgb(163, 209, 220) }, 0, 0);
        panel.Controls.Add(previousArabic, 0, 1);
        panel.Controls.Add(previousEnglish, 0, 2);
        return panel;
    }

    private static RichTextBox CaptionBox(bool rtl, int size, Color textColor)
    {
        return new RichTextBox {
            Dock = DockStyle.Fill, ReadOnly = true, TabStop = false, WordWrap = true,
            DetectUrls = false, BorderStyle = BorderStyle.None,
            RightToLeft = rtl ? RightToLeft.Yes : RightToLeft.No,
            BackColor = Color.FromArgb(21, 39, 55), ForeColor = textColor,
            Font = new Font("Segoe UI", size, rtl ? FontStyle.Bold : FontStyle.Regular)
        };
    }

    private static Control CaptionPanel(RichTextBox caption, string name, bool rtl)
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = caption.BackColor,
                                Padding = new Padding(17, 12, 17, 9),
                                Margin = new Padding(0, 0, 0, 8) };
        var label = new Label { Text = name, Dock = DockStyle.Top, Height = 29,
                                ForeColor = Color.FromArgb(163, 209, 220),
                                TextAlign = rtl ? ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft };
        panel.Controls.Add(caption);
        panel.Controls.Add(label);
        return panel;
    }

    private void AddButton(FlowLayoutPanel parent, Button button, string text, Action action)
    {
        button.Text = text;
        button.AutoSize = true;
        button.Height = 34;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(74, 103, 122);
        button.ForeColor = ForeColor;
        button.BackColor = Color.FromArgb(23, 42, 59);
        button.Click += delegate { action(); };
        parent.Controls.Add(button);
    }

    private async void StartEngine()
    {
        var root = Path.GetDirectoryName(typeof(CaptionWindow).Assembly.Location);
        string python;
        try {
            python = await System.Threading.Tasks.Task.Run(() => PortableSetup.Prepare(message =>
                OnUi(delegate { status.Text = message; })));
        } catch (Exception problem) {
            if (!closing) status.Text = "Setup failed. " + problem.GetBaseException().Message + " Reopen to retry.";
            return;
        }
        if (closing) return;
        var info = new ProcessStartInfo(python, "-I -B -u captions.py") {
            WorkingDirectory = PortableSetup.WorkingDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        info.EnvironmentVariables["TEMP"] = Path.Combine(root, "temp");
        info.EnvironmentVariables["TMP"] = info.EnvironmentVariables["TEMP"];
        try {
            engine = new Process { StartInfo = info, EnableRaisingEvents = true };
            engine.OutputDataReceived += delegate(object sender, DataReceivedEventArgs args) {
                if (args.Data != null) OnUi(delegate { Receive(args.Data); });
            };
            engine.ErrorDataReceived += delegate { };
            engine.Exited += delegate { OnUi(delegate {
                SetIdle();
                start.Enabled = refresh.Enabled = microphones.Enabled = false;
                status.Text = "The caption engine stopped. Reopen the app to try again.";
            }); };
            engine.Start();
            engine.BeginOutputReadLine();
            engine.BeginErrorReadLine();
        } catch (System.ComponentModel.Win32Exception error) {
            status.Text = "Could not start the caption engine. " + error.Message;
        }
    }

    private void OnUi(Action action)
    {
        if (closing) return;
        try { BeginInvoke(action); }
        catch (InvalidOperationException) { }
    }

    private void Send(string action, int device = -1)
    {
        try {
            if (engine != null && !engine.HasExited)
                engine.StandardInput.WriteLine(json.Serialize(new { action = action, device = device }));
        } catch (IOException) {
            status.Text = "The caption engine stopped. Reopen the app to try again.";
        }
    }

    private void StartListening()
    {
        var mic = microphones.SelectedItem as Microphone;
        if (mic == null) return;
        displayPaused = false;
        pause.Text = "Pause captions";
        pause.Enabled = false;
        ClearCaptions();
        acceptingCaptions = true;
        lastError = null;
        start.Enabled = refresh.Enabled = microphones.Enabled = false;
        stop.Enabled = true;
        status.Text = "Preparing the local speech and translation models…";
        Send("start", mic.Id);
    }

    private void StopListening()
    {
        acceptingCaptions = false;
        if (captionTimer.Enabled) ShowCaptions();
        stop.Enabled = pause.Enabled = false;
        status.Text = "Stopping…";
        Send("stop");
    }

    private void TogglePause()
    {
        displayPaused = !displayPaused;
        pause.Text = displayPaused ? "Resume captions" : "Pause captions";
        if (displayPaused) {
            captionTimer.Stop();
            status.Text = "Captions paused  •  Microphone still listening";
        } else {
            if (latest != null) ShowCaptions();
            pause.Enabled = acceptingCaptions;
            status.Text = acceptingCaptions ? "Listening  •  Processing on this laptop"
                                            : lastError ?? "Stopped";
        }
    }

    private void ClearCaptions()
    {
        captionTimer.Stop();
        captionAge.Reset();
        latest = previous = null;
        SetCaptionPair(arabic, english, null);
        SetCaptionPair(previousArabic, previousEnglish, null);
        clearPending = true;
        Send("clear");
    }

    private void SetIdle()
    {
        acceptingCaptions = false;
        if (captionTimer.Enabled) ShowCaptions();
        stop.Enabled = false;
        pause.Enabled = displayPaused;
        refresh.Enabled = microphones.Enabled = true;
        start.Enabled = microphones.SelectedItem != null;
    }

    private void Receive(string line)
    {
        Dictionary<string, object> message;
        try { message = json.Deserialize<Dictionary<string, object>>(line); }
        catch (ArgumentException) { return; }
        if (message == null || !message.ContainsKey("event")) return;
        switch ((string)message["event"]) {
            case "devices":
                var prior = microphones.SelectedItem as Microphone;
                int wanted = prior == null ? Convert.ToInt32(message["default"]) : prior.Id;
                microphones.Items.Clear();
                foreach (Dictionary<string, object> item in (IEnumerable)message["devices"]) {
                    var microphone = new Microphone(Convert.ToInt32(item["id"]), (string)item["name"]);
                    int index = microphones.Items.Add(microphone);
                    if (microphone.Id == wanted) microphones.SelectedIndex = index;
                }
                if (microphones.SelectedIndex < 0 && microphones.Items.Count > 0)
                    microphones.SelectedIndex = 0;
                SetIdle();
                status.Text = microphones.Items.Count > 0 ? "Ready. Choose a microphone and select Start."
                    : "No microphone found. Connect or enable one, then select Refresh.";
                break;
            case "listening":
                if (acceptingCaptions) {
                    pause.Enabled = true;
                    status.Text = "Listening  •  Processing on this laptop";
                }
                break;
            case "caption":
                if (acceptingCaptions && !clearPending) {
                    QueueCaption(new Caption(Convert.ToInt32(message["segment"]),
                                             (string)message["arabic"], (string)message["english"]));
                }
                break;
            case "cleared":
                clearPending = false;
                break;
            case "error":
                lastError = (string)message["message"];
                status.Text = lastError;
                break;
            case "stopped":
                SetIdle();
                status.Text = lastError ?? "Stopped";
                break;
        }
    }

    private void QueueCaption(Caption caption)
    {
        if (latest != null && latest.Segment != caption.Segment) previous = latest;
        latest = caption;
        if (displayPaused) return;
        long remaining = CaptionIntervalMs - captionAge.ElapsedMilliseconds;
        if (!captionAge.IsRunning || remaining <= 0) {
            ShowCaptions();
        } else if (!captionTimer.Enabled) {
            captionTimer.Interval = (int)remaining;
            captionTimer.Start();
        }
    }

    private void ShowCaptions()
    {
        captionTimer.Stop();
        if (displayPaused) return;
        SetCaptionPair(arabic, english, latest);
        SetCaptionPair(previousArabic, previousEnglish, previous);
        captionAge.Restart();
    }

    private static void SetCaptionPair(RichTextBox arabicBox, RichTextBox englishBox, Caption caption)
    {
        SetCaption(arabicBox, caption == null ? "" : caption.Arabic, HorizontalAlignment.Right);
        SetCaption(englishBox, caption == null ? "" : caption.English, HorizontalAlignment.Left);
    }

    private static void SetCaption(RichTextBox box, string text, HorizontalAlignment alignment)
    {
        if (box.Text == text) return;
        box.Text = text;
        box.SelectAll();
        box.SelectionAlignment = alignment;
        box.Select(0, 0);
        box.ScrollToCaret();
        box.ClearUndo();
    }

    private sealed class Caption
    {
        internal readonly int Segment;
        internal readonly string Arabic;
        internal readonly string English;
        internal Caption(int segment, string arabic, string english)
        {
            Segment = segment;
            Arabic = arabic;
            English = english;
        }
    }

    private sealed class Microphone
    {
        internal readonly int Id;
        private readonly string name;
        internal Microphone(int id, string name) { Id = id; this.name = name; }
        public override string ToString() { return name; }
    }
}
