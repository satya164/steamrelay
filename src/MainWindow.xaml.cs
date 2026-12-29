using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Threading.Tasks;
using System.Windows.Automation;
using Forms = System.Windows.Forms;

public partial class MainWindow : Window
{
    static readonly string defaultFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamRelay", "settings.json");
    readonly string file;
    readonly string? startupFolder;
    Settings config;
    int generation;
    bool saving;
    Task stopping = Task.CompletedTask;
    volatile bool closing;
    MonitorSession? session;
    Snapshot? latest;
    readonly System.Collections.ObjectModel.ObservableCollection<DownloadRow> rows = new();
    string detail = "", state = "Starting";
    const string SettingsError = "Could not save settings. Check disk space and folder permissions.";
    Forms.NotifyIcon tray;
    double[] samples = Array.Empty<double>();
    void ThemeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Dispatcher.InvokeAsync(Theme);
    void Theme()
    {
        this.Resources["Accent"] = SystemParameters.HighContrast ? SystemColors.HighlightBrush : SystemColors.AccentColorBrush;
    }

    void ShowPassword(bool show)
    {
        var plain = VisiblePassword;
        if ((plain.Visibility == Visibility.Visible) == show)
            return;
        var secret = Pass;
        if (show)
        {
            plain.Text = secret.Password;
            plain.CaretIndex = plain.Text.Length;
        }
        else
        {
            secret.Password = plain.Text;
            plain.Clear();
        }

        secret.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        plain.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        var button = RevealPassword;
        string hint = show ? "Hide password" : "Show password";
        button.ToolTip = hint;
        System.Windows.Automation.AutomationProperties.SetName(button, hint);
        Eye.Text = show ? "\uED1A" : "\uE890";
    }

    internal MainWindow(Settings c, string notice, string? settingsPath = null, string? startupDirectory = null)
    {
        file = settingsPath ?? defaultFile;
        startupFolder = startupDirectory;
        InitializeComponent();
        Theme();
        using var iconData = Application.GetResourceStream(new Uri("/SteamRelay;component/SteamRelay.ico", UriKind.Relative)).Stream;
        var icons = new IconBitmapDecoder(iconData, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        this.Icon = icons.Frames.Last();
        Games.ItemsSource = rows;
        var nav = Nav;
        nav.SelectionChanged += delegate
        {
            Downloads.Visibility = nav.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            SettingsPage.Visibility = nav.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        };
        Plot.SizeChanged += delegate
        {
            Graph();
        };
        string password = c.Password();
        config = c;
        Host.Text = c.host;
        Port.Text = c.port.ToString();
        User.Text = c.user;
        Prefix.Text = c.prefix;
        Root.Text = c.root;
        Pass.Password = password;
        var tls = Tls;
        tls.IsChecked = c.tls;
        tls.Checked += UpdatePort;
        tls.Unchecked += UpdatePort;
        void UpdatePort(object sender, RoutedEventArgs args)
        {
            var p = Port;
            if (p.Text == "1883" || p.Text == "8883")
                p.Text = tls.IsChecked == true ? "8883" : "1883";
        }
        Browse.Click += delegate
        {
            var picker = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Choose the Steam installation folder"
            };
            if (picker.ShowDialog(this) == true)
                Root.Text = picker.FolderName;
        };
        ConnectButton.Click += delegate
        {
            Connect();
        };
        DisconnectButton.Click += delegate
        {
            Disconnect();
        };
        RevealPassword.Click += delegate
        {
            ShowPassword(VisiblePassword.Visibility != Visibility.Visible);
        };
        nav.SelectionChanged += delegate
        {
            ShowPassword(false);
            UpdateDetail();
        };
        this.Deactivated += delegate
        {
            ShowPassword(false);
        };
        this.IsVisibleChanged += delegate
        {
            if (!this.IsVisible)
                ShowPassword(false);
            else if (latest != null)
                Display(latest);
        };
        BindStartup();
        SystemParameters.StaticPropertyChanged += ThemeChanged;
        tray = new Forms.NotifyIcon
        {
            Text = "Steam Relay",
            Visible = true
        };
        using var trayData = Application.GetResourceStream(new Uri("/SteamRelay;component/SteamRelay.ico", UriKind.Relative)).Stream;
        using var trayIcon = new System.Drawing.Icon(trayData, 32, 32);
        tray.Icon = (System.Drawing.Icon)trayIcon.Clone();
        SetupTrayMenu();
        this.Closing += (_, e) =>
        {
            if (!closing)
            {
                e.Cancel = true;
                ShowPassword(false);
                this.Hide();
            }
        };
        Application.Current.SessionEnding += delegate
        {
            closing = true;
        };
        this.StateChanged += delegate
        {
            if (this.WindowState == WindowState.Minimized)
                this.Hide();
        };
        this.Closed += async delegate
        {
            closing = true;
            SystemParameters.StaticPropertyChanged -= ThemeChanged;
            trayMenu.IsOpen = false;
            generation++;
            tray.Icon?.Dispose();
            tray.Dispose();
            if (session != null) await session.StopAsync();
            await stopping;
            if (await writes.WaitAsync(TimeSpan.FromSeconds(3))) writes.Release();
            Application.Current.Shutdown();
        };
        Start(c);
        if (notice != "") { nav.SelectedIndex = 1; MessageBox.Show(notice, "Steam Relay"); }
    }

    async void Start(Settings next)
    {
        int version = ++generation;
        if (session != null) stopping = session.StopAsync();
        session = null;
        if (config.root != next.root)
        {
            latest = null;
            rows.Clear();
            samples = Array.Empty<double>();
            Graph();
            QueueTitle.Text = "Queue";
            Libraries.Text = "";
            Rate.Text = "";
            Stamp.Text = "";
            EmptyQueue.Visibility = Visibility.Collapsed;
        }

        config = next;
        DisconnectButton.IsEnabled = next.host != "";
        Status(next.host == "" ? "Local preview" : "Connecting", "");
        await stopping;
        if (version != generation || closing) return;
        void Post(Action callback) => Dispatcher.InvokeAsync(() => { if (!closing && version == generation) callback(); });
        session = new MonitorSession(next, data => Post(() => Receive(data)), (label, message) => Post(() => Status(label, message)));
        session.Start();
    }

    void Receive(Snapshot? data)
    {
        string warning = data?.Warning ?? "Steam data is unavailable. Check the installation folder and library access. Previous results may be stale.";
        var changed = Warning.Text != warning;
        Warning.Text = warning;
        Warning.Visibility = warning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (changed && warning.Length > 0) Announce(Warning);
        if (data == null)
            return;
        latest = data;
        if (this.IsVisible)
            Display(data);
    }

    async void Connect()
    {
        ShowPassword(false);
        if (!int.TryParse(Port.Text, out int port))
        {
            MessageBox.Show(this, "Use a port between 1 and 65535.");
            return;
        }

        var c = config with
        {
            host = Host.Text.Trim(),
            port = port,
            user = User.Text,
            tls = Tls.IsChecked == true,
            root = Root.Text.Trim(),
            prefix = Prefix.Text.Trim().Trim('/')
        };
        if (c.host == "")
        {
            MessageBox.Show(this, "Enter the MQTT broker host or IP address.");
            return;
        }

        if (saving) return;
        try { c = c.WithPassword(Pass.Password); }
        catch (System.Security.Cryptography.CryptographicException) { MessageBox.Show(this, "Windows could not protect this password. Check your Windows profile and try again."); return; }
        if (c.Validate() is string error) { MessageBox.Show(this, error); return; }
        int version = generation;
        saving = true; ConnectButton.IsEnabled = false;
        try
        {
            bool valid = await Task.Run(() => Settings.IsSteamFolder(c.root));
            if (version != generation || closing) return;
            if (!valid)
            {
                MessageBox.Show(this, "Select the Steam installation folder containing steamapps."); return;
            }
            await StoreAsync(c);
            if (version == generation && !closing) Start(c);
        }
        catch (Exception) { if (!closing) MessageBox.Show(this, SettingsError); }
        finally { saving = false; ConnectButton.IsEnabled = true; }
    }

    readonly System.Threading.SemaphoreSlim writes = new(1, 1);
    async Task StoreAsync(Settings value)
    {
        await writes.WaitAsync();
        try { await Task.Run(() => value.Save(file)); }
        finally { writes.Release(); }
    }

    async void Disconnect()
    {
        ShowPassword(false);
        var disconnected = config with { host = "" };
        Start(disconnected);
        try { await StoreAsync(disconnected); }
        catch (Exception) { if (!closing) MessageBox.Show(this, "Disconnected for this session. The previous connection may return at sign-in. " + SettingsError); }
    }

    static void Announce(TextBlock text)
    {
        if (!text.IsVisible || !System.Windows.Automation.Peers.AutomationPeer.ListenerExists(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged)) return;
        System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(text)?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }
    void Status(string label, string message)
    {
        var changed = state != label;
        state = label;
        detail = message;
        Link.Text = label;
        if (changed) Announce(Link);
        UpdateDetail();
    }

    void UpdateDetail()
    {
        Message.Text = detail;
        Message.Visibility = detail != "" && (state == "Retrying" || Nav.SelectedIndex == 1) ? Visibility.Visible : Visibility.Collapsed;
    }

    void Display(Snapshot data)
    {
        if (!samples.SequenceEqual(data.Samples))
        {
            samples = data.Samples;
            Graph();
        }

        Rate.Text = $"{data.Rate:0.0} MB/s";
        Stamp.Text = "Updated " + data.Time.ToLongTimeString();
        int count = data.Games.Count;
        QueueTitle.Text = count == 0 ? "Queue" : "Queue  ·  " + count;
        Libraries.Text = data.Libraries == 1 ? "1 library" : data.Libraries + " libraries";
        EmptyQueue.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        while (rows.Count > count)
            rows.RemoveAt(rows.Count - 1);
        for (int i = 0; i < count; i++)
        {
            if (i == rows.Count)
                rows.Add(new DownloadRow(data.Games[i]));
            else if (rows[i].Game != data.Games[i])
                rows[i] = new DownloadRow(data.Games[i]);
        }
    }

    void Graph()
    {
        var plot = Plot;
        double width = plot.ActualWidth, height = plot.ActualHeight;
        var points = new PointCollection();
        double peak = samples.DefaultIfEmpty().Max();
        if (samples.Length > 1)
            for (int i = 0; i < samples.Length; i++)
                points.Add(new Point(i * width / (samples.Length - 1), height - 2 - (height - 8) * samples[i] / (peak > 0 ? peak : 1)));
        Line.Points = points;
        var fill = points.Clone();
        fill.Add(new Point(width, height));
        fill.Add(new Point(0, height));
        Area.Points = fill;
        NoData.Visibility = points.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        Peak.Text = peak > 0 ? $"Peak  {peak:0.0} MB/s" : "";
        var summary = samples.Length < 2 ? "Waiting for speed samples" : $"Download speed changed from {samples[0]:0.0} to {samples[^1]:0.0} megabytes per second across {samples.Length} samples. Peak {peak:0.0}.";
        AutomationProperties.SetName(plot, summary);
        AutomationProperties.SetHelpText(Rate, summary);
        Samples.Text = samples.Length > 1 ? $"Last {samples.Length} samples" : "";
    }
}



