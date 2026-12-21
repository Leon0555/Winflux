using System;
using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Winflux.Setup
{
    internal sealed class SetupWindow
    {
        readonly Window view = (Window)XamlReader.Parse(PackagePins.Layout);
        readonly bool upgrade = Install.Existing;
        bool busy, finished;
        int result = 1223;
        readonly SetupArt art;

        T Find<T>(string name) where T : class { return (T)view.FindName(name); }
        Button Btn(string name) { return Find<Button>(name); }
        TextBox Folder { get { return Find<TextBox>("Folder"); } }
        CheckBox Link { get { return Find<CheckBox>("Link"); } }
        void Show(string name, bool show)
        {
            Find<UIElement>(name).Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        void Text(string name, string value) { Find<TextBlock>(name).Text = value; }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        internal SetupWindow()
        {
            view.Title = upgrade ? "更新 Winflux" : "安装 Winflux";
            view.MaxHeight = SystemParameters.WorkArea.Height;
            view.MaxWidth = SystemParameters.WorkArea.Width;
            view.SourceInitialized += delegate
            {
                int rounded = 2;
                DwmSetWindowAttribute(new WindowInteropHelper(view).Handle, 33, ref rounded, sizeof(int));
            };
            art = new SetupArt(Find<Canvas>("Artwork"), Find<System.Windows.Shapes.Path>("Logo"));
            Text("Version", PackagePins.Release);
            Folder.Text = Install.Target;
            Btn("Min").Click += delegate { view.WindowState = WindowState.Minimized; };
            Btn("Exit").Click += delegate { view.Close(); };
            view.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) { e.Cancel = busy; };
            Find<Grid>("Caption").MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                if (e.OriginalSource == sender && e.LeftButton == MouseButtonState.Pressed) view.DragMove();
            };
            view.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key != Key.Escape || busy) return;
                e.Handled = true;
                if (!finished && Folder.IsVisible) Expand(false);
                else view.Close();
            };
            if (upgrade)
            {
                Text("Lead", "更新将保留你的代理、规则和偏好设置");
                Btn("InstallNow").Content = "立即更新";
                Show("Reset", Folder.Text != Install.DefaultRoot);
                Link.IsChecked = Install.HasDesktopLink();
            }
            Btn("Custom").Click += delegate { Expand(!Folder.IsVisible); };
            Btn("Browse").Click += delegate
            {
                try
                {
                    string dir = FolderPicker.Choose(new WindowInteropHelper(view).Handle);
                    if (dir != null)
                        Folder.Text = string.Equals(Path.GetFileName(dir), "Winflux", StringComparison.OrdinalIgnoreCase)
                            ? dir : Path.Combine(dir, "Winflux");
                }
                catch { Notice("无法打开文件夹选择器。请直接填写安装位置。"); }
            };
            Btn("Reset").Click += delegate { Folder.Text = Install.DefaultRoot; Folder.Focus(); };
            Btn("OtherPath").Click += delegate
            {
                Folder.Text = (string)Btn("OtherPath").Tag;
                Folder.Focus();
                Folder.CaretIndex = Folder.Text.Length;
            };
            Folder.TextChanged += delegate
            {
                Show("Reset", Folder.Text != Install.DefaultRoot);
                Notice("");
            };
            Btn("InstallNow").Click += delegate { Start(); };
            Btn("Open").Click += delegate { Launch(); };
            Btn("Later").Click += delegate { view.Close(); };
        }

        internal int Run()
        {
            view.ShowDialog();
            return result;
        }

        void Expand(bool expanded)
        {
            Show("Settings", expanded);
            Find<System.Windows.Shapes.Path>("Arrow").RenderTransform = new RotateTransform(expanded ? 180 : 0);
            Btn("Custom").Foreground = (Brush)new BrushConverter().ConvertFromString(expanded ? "#AD3813" : "#47474B");
            if (expanded) Folder.Focus();
            else Btn("Custom").Focus();
        }

        void Notice(string message)
        {
            Show("OtherPath", false);
            Text("Notice", message);
            Show("Notice", message.Length != 0);
            if (message.Length != 0)
                view.Dispatcher.BeginInvoke(new Action(Find<ScrollViewer>("Scroll").ScrollToBottom), DispatcherPriority.Loaded);
        }

        void Start()
        {
            if (busy || finished) return;
            Notice("");
            {
                try
                {
                    Folder.Text = Install.InputPath(Folder.Text);
                    Install.Target = Install.ValidateDestination(Folder.Text);
                }
                catch (Exception error)
                {
                    Expand(true);
                    Notice(Install.DestinationError(error));
                    string alternative = Install.Alternative(Folder.Text);
                    if (alternative.Length != 0)
                    {
                        Btn("OtherPath").Tag = alternative;
                        Btn("OtherPath").Content = "改用 " + alternative;
                        Show("OtherPath", true);
                    }
                    return;
                }
            }
            if (upgrade && Install.DesktopOpen() && !Install.MayBeCurrent())
            {
                Notice("请先停止代理，右键托盘图标选择「退出 Winflux」，再点「立即更新」。");
                return;
            }
            try { if (!Program.DesktopRuntimeReady(view.Title)) return; }
            catch { Notice(Program.ErrorText(21)); return; }
            busy = true;
            Show("Entry", false);
            Show("Working", true);
            Btn("Exit").IsEnabled = false;
            Text("Lead", upgrade ? "正在更新" : "正在安装");
            art.Animate(true);
            Report(4);
            var thread = new Thread(new ThreadStart(delegate
            {
                SetupHandoffProbe.OnProgress = delegate(int value)
                {
                    view.Dispatcher.BeginInvoke(new Action(delegate { Report(value); }));
                };
                int code;
                try { code = Program.Perform(new string[0]); }
                finally { SetupHandoffProbe.OnProgress = null; }
                view.Dispatcher.BeginInvoke(new Action(delegate { Complete(code); }));
            }));
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        void Report(int value)
        {
            if (!busy) return;
            string step = value < 16 ? "检查安装环境和授权" :
                value < 30 ? "校验安装文件" :
                value < 60 ? (upgrade ? "备份并更新程序文件" : "写入应用文件") :
                value < 80 ? (upgrade ? "更新后台服务" : "安装后台服务") :
                value < 94 ? "核对服务和配置" : "完成安装";
            Text("Step", step);
            Text("Percent", value.ToString(CultureInfo.InvariantCulture) + "%");
            Border bar = Find<Border>("Progress");
            double target = 3.36 * value;
            if (SystemParameters.ClientAreaAnimation && value < 100)
                bar.BeginAnimation(FrameworkElement.WidthProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(125)));
            else
            {
                bar.BeginAnimation(FrameworkElement.WidthProperty, null);
                bar.Width = target;
            }
        }

        void Complete(int code)
        {
            art.Animate(false);
            if (code != 0 && code != 38 && code != 39 && code != 43 && code != 44)
            {
                busy = false;
                Btn("Exit").IsEnabled = true;
                Show("Working", false);
                Show("Entry", true);
                Text("Lead", upgrade ? "更新将保留你的代理、规则和偏好设置" : "让每个应用走自己的线路");
                if (code == 48) Expand(true);
                Notice(code == 1223 ? "已取消授权，未开始安装。" : Program.ErrorText(code) + "（代码 " + code + "）");
                result = code;
                return;
            }

            Install.Split = true;
            Install.Switching = true;
            Report(96);
            string warning = code == 38 ? "旧配置备份未能清理，请先保留。" :
                code == 44 ? "旧文件备份未能清理，请先保留。" : "";
            try { Install.MakeLink(false); }
            catch { warning += "无法创建开始菜单快捷方式。"; }
            try { Install.SetDesktopLink(Link.IsChecked == true); }
            catch { warning += "未能更改桌面快捷方式，请检查是否有同名文件。"; }
            Report(100);
            result = 0;
            var reveal = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            reveal.Tick += delegate
            {
                reveal.Stop();
                finished = true;
                busy = false;
                Btn("Exit").IsEnabled = true;
                Show("Working", false);
                Show("Finish", true);
                Show("Tick", true);
                Btn("InstallNow").IsDefault = false;
                Btn("Open").IsDefault = true;
                Text("Lead", code == 43 ? "已是当前版本" : upgrade ? "更新完成" : "安装完成");
                Notice(warning);
            };
            reveal.Start();
        }

        void Launch()
        {
            try
            {
                if (AppRoute.Contracts.InstallLocation.Registered() != Install.Target || !File.Exists(Install.Desktop))
                    throw new IOException();
                if (!Install.IsAdministrator())
                    Process.Start(new ProcessStartInfo(Install.Desktop) { WorkingDirectory = Install.Target, UseShellExecute = false });
                else
                {
                    // Let the signed-in shell launch the desktop with its own token.
                    var owner = Native.ReadDesktopOwner();
                    using (var user = WindowsIdentity.GetCurrent())
                        if (owner.Sid != user.User.Value) throw new UnauthorizedAccessException();
                    dynamic windows = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), true));
                    object location = 0, root = null;
                    int hwnd;
                    dynamic shell = windows.FindWindowSW(ref location, ref root, 8, out hwnd, 1);
                    shell.Document.Application.ShellExecute(Install.Desktop, "", Install.Target, "open", 1);
                }
                view.Close();
            }
            catch { Notice("请从开始菜单打开 Winflux，或运行 " + Install.Desktop); }
        }
    }
}
