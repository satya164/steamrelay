using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using Xunit;

public class DesktopTests
{
    [Fact]
    public async Task TrayPasswordAndLoginShortcut()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            string dir = Directory.CreateTempSubdirectory("RelayWindow").FullName;
            try
            {
                var app = new RelayApplication();
                app.InitializeComponent();
                var window = new MainWindow(new Settings { root = dir }, "", Path.Combine(dir, "settings.json"), dir)
                {
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                app.MainWindow = window;
                Exception? failure = null;
                window.Loaded += async (_, _) =>
                {
                    try
                    {
                        window.Nav.SelectedIndex = 1;
                        window.Pass.Password = "fixture";
                        var peer = new ButtonAutomationPeer(window.RevealPassword);
                        Assert.Equal("Show password", peer.GetName());
                        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
                        await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        Assert.Equal("fixture", window.VisiblePassword.Text);
                        window.Nav.SelectedIndex = 0;
                        Assert.Empty(window.VisiblePassword.Text);
                        window.Nav.SelectedIndex = 1;
                        var toggle = new CheckBoxAutomationPeer(window.StartupOption);
                        var provider = Assert.IsAssignableFrom<IToggleProvider>(toggle.GetPattern(PatternInterface.Toggle));
                        provider.Toggle(); await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        Assert.True(File.Exists(Path.Combine(dir, "Steam Relay.lnk")));
                        provider.Toggle(); await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        Assert.False(File.Exists(Path.Combine(dir, "Steam Relay.lnk")));
                        window.Close();
                        Assert.False(window.IsVisible);
                        window.Reveal();
                        Assert.True(window.IsVisible);
                    }
                    catch (Exception e) { failure = e; }
                    finally { window.Exit(); }
                };
                window.Show();
                app.Run();
                if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                result.SetResult();
            }
            catch (Exception e) { result.TrySetException(e); }
            finally { Directory.Delete(dir, true); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}


