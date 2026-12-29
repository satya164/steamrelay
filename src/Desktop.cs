
using System;
using System.Linq;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Forms = System.Windows.Forms;

public partial class MainWindow
{
    readonly ContextMenu trayMenu = new();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hwnd);
    void SetupTrayMenu()
    {
        trayMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        trayMenu.StaysOpen = false;
        trayMenu.UseLayoutRounding = true;
        trayMenu.FontFamily = FontFamily;
        trayMenu.MinWidth = 204;
        MenuItem Entry(string label, string symbol)
        {
            var item = new MenuItem
            {
                Header = label,
                Icon = new TextBlock
                {
                    Text = symbol,
                    FontFamily = new FontFamily("Segoe Fluent Icons"),
                    FontSize = 16,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            };
            System.Windows.Automation.AutomationProperties.SetName(item, label);
            trayMenu.Items.Add(item);
            return item;
        }

        var openItem = Entry("Open Steam Relay", "\uE8A7");
        trayMenu.Items.Add(new Separator());
        var exitItem = Entry("Exit", "\uE7E8");
        openItem.Click += delegate
        {
            trayMenu.IsOpen = false;
            Reveal();
        };
        exitItem.Click += delegate
        {
            trayMenu.IsOpen = false;
            Exit();
        };
        trayMenu.Opened += delegate
        {
            var source = PresentationSource.FromVisual(trayMenu) as System.Windows.Interop.HwndSource;
            if (source != null)
                SetForegroundWindow(source.Handle);
        };
        tray.MouseUp += TrayMouseUp;
        tray.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                Reveal();
        };
    }

    internal void Exit() { closing = true; Close(); }
    void TrayMouseUp(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button != Forms.MouseButtons.Right || closing)
            return;
        trayMenu.IsOpen = false;
        trayMenu.IsOpen = true;
    }

    internal void Reveal()
    {
        if (trayMenu != null)
            trayMenu.IsOpen = false;
        this.Show();
        if (this.WindowState == WindowState.Minimized)
            this.WindowState = WindowState.Normal;
        this.Activate();
    }


    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int pid);

    static void RunSingle(bool hidden, string name)
    {
        using var mutex = new Mutex(true, name, out bool first);
        if (!first && hidden)
            return;
        using var request = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Reveal");
        using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateOrOpen(name + ".Owner", 4);
        using var view = map.CreateViewAccessor();
        if (!first)
        {
            int pid = 0;
            for (int i = 0; i < 80 && pid == 0; i++)
            {
                pid = view.ReadInt32(0);
                if (pid == 0)
                    Thread.Sleep(25);
            }

            if (pid != 0)
            {

                AllowSetForegroundWindow(pid);

                request.Set();
            }
            else
                MessageBox.Show("An older version of Steam Relay is running. Exit it from the tray once to finish upgrading.");
            return;
        }

        using var update = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".ExitForUpdate");
        view.Write(0, Environment.ProcessId);
        var app = new RelayApplication();
        app.InitializeComponent();
        var ui = LoadWindow();
        app.MainWindow = ui;
        // Let the updater use the same cleanup path as Exit in the tray menu.
        var shutdown = ThreadPool.RegisterWaitForSingleObject(update, (_, _) =>
            app.Dispatcher.InvokeAsync(() => { if (!ui.closing) ui.Exit(); }),
            null, Timeout.Infinite, true);
        var registration = ThreadPool.RegisterWaitForSingleObject(request, (_, expired) =>
        {
            app.Dispatcher.InvokeAsync(() =>
            {
                if (ui.closing)
                    return;
                ui.Reveal();
                app.Dispatcher.InvokeAsync(() =>
                {
                    if (ui.closing || !ui.IsVisible)
                        return;
                    ui.Activate();

                }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            });
        }, null, Timeout.Infinite, false);

        try
        {
            if (!hidden)
                ui.Show();
            app.Run();
        }
        finally
        {
            shutdown.Unregister(null);
            registration.Unregister(null);
            view.Write(0, 0);
        }
    }


    static MainWindow LoadWindow()
    {
        Settings settings; string notice;
        try { settings = Settings.Restore(defaultFile, out notice); }
        catch (Exception error) { Diagnostics.Log.Record("Settings load", error); settings = Settings.FirstRun(); notice = "Unable to read settings. Verify the file and re-enter your broker details."; }
        return new MainWindow(settings, notice);
    }

    [STAThread]
    static void Main(string[] args)
    {
        Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
        RunSingle(args.Contains("--tray"), @"Local\SteamRelayMonitor");
    }
}




