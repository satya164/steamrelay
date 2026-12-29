using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

public partial class MainWindow
{
    string StartupPath()
    {

        var folder = startupFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        if (string.IsNullOrEmpty(folder))
            throw new IOException("Windows could not locate your Startup folder.");
        return Path.Combine(folder, "Steam Relay.lnk");

    }

    static dynamic Shortcut(string path)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException()) ?? throw new InvalidOperationException();
        return shell.CreateShortcut(path);
    }

    const string StartupDescription = "Steam Relay login [8a908849-d776-4821-93bb-e6cc8283fd85]";
    static bool Owned(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            return false;
        dynamic link = Shortcut(path);
        return link.Arguments == "--tray" && (link.Description == StartupDescription || (link.Description == "Start Steam Relay in the system tray" && Regex.IsMatch(Path.GetFileName((string)link.TargetPath), @"^SteamRelay(-v[0-9.]+)?\.exe$", RegexOptions.IgnoreCase)));
    }

    void SetStartup(bool on)
    {
        string path = StartupPath();
        if (File.Exists(path) && !Owned(path))
            throw new IOException();
        if (!on)
        {
            File.Delete(path);
            return;
        }

        string? exe = Environment.ProcessPath;
        if (!File.Exists(exe))
            throw new IOException("Open Steam Relay from its executable to enable startup.");
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException());
        dynamic link = Shortcut(path);
        link.TargetPath = exe;
        link.Arguments = "--tray";
        link.WorkingDirectory = Path.GetDirectoryName(exe);
        link.Description = StartupDescription;
        link.Save();
        if (!File.Exists(path))
            throw new IOException("Windows did not save the startup shortcut.");
    }

    void BindStartup()
    {
        var option = StartupOption;
        try
        {
            string path = StartupPath();
            if (File.Exists(path) && !Owned(path))
            {
                option.IsEnabled = false;
                option.Content = "Rename the existing Steam Relay shortcut in your Startup folder.";
                return;
            }

            option.IsChecked = File.Exists(path);
            if (option.IsChecked == true)
            {
                dynamic link = Shortcut(path);
                string? exe = Environment.ProcessPath;
                if (link.Arguments == "--tray" && File.Exists(exe) && !string.Equals((string)link.TargetPath, exe, StringComparison.OrdinalIgnoreCase))
                    SetStartup(true);
            }
        }
        catch (Exception)
        {
            option.IsEnabled = false;
            option.Content = "Check access to your Windows Startup folder.";
            return;
        }

        bool reverting = false;
        option.Checked += Apply;
        option.Unchecked += Apply;
        void Apply(object sender, RoutedEventArgs args)
        {
            if (reverting) return;
            bool enabled = option.IsChecked == true;
            try
            {
                SetStartup(enabled);
            }
            catch (Exception)
            {
                reverting = true;
                option.IsChecked = !enabled;
                reverting = false;
                MessageBox.Show(this, "Check the Steam Relay shortcut and Windows Startup folder permissions.", "Startup setting");
            }
        }
    }
}



