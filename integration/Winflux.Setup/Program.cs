using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyProduct("Winflux")]
[assembly: AssemblyCopyright("Copyright (c) 2026 AppRoute contributors")]
#if WINFLUX_MAINTENANCE
[assembly: AssemblyTitle("Winflux 卸载程序")]
[assembly: AssemblyDescription("Winflux 卸载程序 · Windows 11 x64")]
#else
[assembly: AssemblyTitle("Winflux 安装程序")]
[assembly: AssemblyDescription("Winflux 安装程序 · Windows 11 x64")]
#endif
namespace Winflux.Setup
{
    internal static class Package
    {
        internal const string Uninstaller = "Uninstall.exe";
        internal static Stream Open(string name)
        {
            var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Winflux." + name);
            if (stream == null)
                throw new InvalidDataException(name);
            return stream;
        }
        internal static string Hash(Stream stream)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        }
        internal static void Verify(Stream stream, string hash)
        {
            if (Hash(stream) != hash)
                throw new InvalidDataException("安装文件校验失败。");
        }
        internal static void Verify(Action<Stream> unpack, string hash)
        {
            using (var sha = SHA256.Create())
            using (var output = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
            {
                unpack(output);
                output.FlushFinalBlock();
                if (BitConverter.ToString(sha.Hash).Replace("-", "") != hash)
                    throw new InvalidDataException("界面文件校验失败。");
            }
        }
        internal static Dictionary<string, string> ReadManifest(Stream manifest, string pin)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Verify(manifest, pin);
            manifest.Position = 0;
            using (var reader = new StreamReader(manifest, new UTF8Encoding(false, true)))
            {
                string row;
                while ((row = reader.ReadLine()) != null)
                {
                    if (!Regex.IsMatch(row, @"\A[A-F0-9]{64}  [a-zA-Z0-9][a-zA-Z0-9_.-]*\z"))
                        throw new InvalidDataException();
                    files.Add(row.Substring(66), row.Substring(0, 64));
                }
            }
            return files;
        }
        internal static Dictionary<string, string> Read(bool verifyContent = false)
        {
            Dictionary<string, string> files;
            using (var manifest = Open("SHA256SUMS"))
                files = ReadManifest(manifest, PackagePins.Manifest);
            if (files.Count != PackagePins.Count || files["AppRoute.Desktop.dll"] != PackagePins.Desktop ||
                !files.ContainsKey(Install.Launcher) || files.ContainsKey(Install.LegacyLauncher) ||
                !files.ContainsKey(UiPayload.Manifest) || files.ContainsKey("WebView2Loader.dll"))
                throw new InvalidDataException();
            if (files["AppRoute.Service.dll"] != PackagePins.Broker ||
                files["WinDivert64.sys"] != PackagePins.Driver)
                throw new InvalidDataException();
            files.Add("SHA256SUMS", PackagePins.Manifest);
#if WINFLUX_MAINTENANCE
            // Removal validates the installed files and their UI index against the
            // pinned inventory. It never needs another copy of the installed binaries.
            if (Assembly.GetExecutingAssembly().GetManifestResourceNames().Length != 2)
                throw new InvalidDataException("卸载程序包含未知资源。");
            UiPayload.Embedded(files);
#else
            foreach (var item in files)
                using (var stream = Open(item.Key))
                    Verify(stream, item.Value);
            if (Assembly.GetExecutingAssembly().GetManifestResourceNames().Length != files.Count + 2)
                throw new InvalidDataException("安装包包含未知资源。");
            using (var tool = Open(Uninstaller))
                Verify(tool, PackagePins.Maintenance);
            var ui = UiPayload.Embedded(files);
            using (var stream = Open(UiPayload.Archive))
            {
                if (verifyContent)
                    ui.Visit(stream, PackagePins.UiArchive, (name, input, expected) => Verify(input, expected));
                else
                    Verify(stream, PackagePins.UiArchive);
            }
#endif
            return files;
        }
    }

    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
#if WINFLUX_LEGACY_RECOVERY
            if(args.Length==1 && args[0]=="--check-legacy") return Install.CheckLegacy();
#endif
            if (args.Length == 1 && args[0] == "--self-check")
            {
                try
                {
                    SetupHandoffProbe.CheckPackageBinding();
                    Package.Read(true);
                    using (var bad = new MemoryStream(new byte[1]))
                    {
                        try
                        {
                            Package.Verify(bad, PackagePins.Manifest);
                            return 11;
                        }
                        catch (InvalidDataException) { }
                    }
                    Install.CheckPolicy();
#if WINFLUX_LEGACY_RECOVERY
                    Install.CheckLegacyPolicy();
#endif
                    return 0;
                }
                catch
                {
                    return 12;
                }
            }
#if WINFLUX_MAINTENANCE
            if (!(args.Length == 1 && args[0] == "--uninstall") &&
                !(args.Length == 2 && args[0] == "--uninstall-worker")) return 13;
#endif
            try { Install.SelectInstallation(); }
            catch
            {
                if (args.Length > 1) return 46;
                return Finish(46, false, "Winflux");
            }
            bool remove = args.Length == 1 && args[0] == "--uninstall";
            if (!remove && args.Length != 0)
            {
                if (args.Length != 2 || (args[0] != "--worker" && args[0] != "--uninstall-worker"))
                    return 13;
                try
                {
                    return SetupHandoffProbe.Execute(args, Install.Run, Install.Remove);
                }
                catch
                {
                    return 14;
                }
            }
            Application.EnableVisualStyles();
            if (!remove)
            {
                try { return new SetupWindow().Run(); }
                catch { return Finish(49, false, "Winflux"); }
            }
            const string title = "卸载 Winflux";
            if (remove && MessageBox.Show("卸载 Winflux 和后台服务？\n\n请先停止分流并退出 Winflux。代理与规则将保留在本机，原账号重装此版本后自动恢复。",
                    title, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                return 1223;
            return Finish(ExecuteUninstall(args, title), true, title);
        }
        const string RuntimePage = "https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0";
        internal static bool DesktopRuntimeReady(string title)
        {
            // Run in the initiating user's UI only. The elevated worker checks again before writing.
            if (Install.RuntimePresent())
                return true;
            using (var dialog = new Form
            {
                Text = title,
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                AutoScaleMode = AutoScaleMode.Dpi,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Font = SystemFonts.MessageBoxFont,
                Padding = new Padding(18)
            })
            using (var body = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false
            })
            {
                var note = new Label
                {
                    AutoSize = true,
                    MaximumSize = new Size(445, 0),
                    Text = "Winflux 需要 .NET 10 桌面运行时 (x64)。\n\n请在微软官网找到「.NET 桌面运行时 10.0」，选择 Windows x64 安装程序。安装完成后，回到这里点「重新检查」。"
                };
                var download = new LinkLabel { Text = "前往微软官网下载", AutoSize = true, Margin = new Padding(3, 12, 3, 14), TabIndex = 0 };
                var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, TabIndex = 1 };
                var retry = new Button { Text = "重新检查", AutoSize = true, MinimumSize = new Size(92, 32), TabIndex = 0 };
                var cancel = new Button { Text = "取消", AutoSize = true, MinimumSize = new Size(76, 32), DialogResult = DialogResult.Cancel, TabIndex = 1 };
                download.LinkClicked += delegate
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(RuntimePage) { UseShellExecute = true });
                    }
                    catch
                    {
                        MessageBox.Show(dialog, "无法打开浏览器。请访问\n" + RuntimePage, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                };
                retry.Click += delegate
                {
                    try
                    {
                        if (Install.RuntimePresent())
                        {
                            dialog.DialogResult = DialogResult.OK;
                            return;
                        }
                        note.Text = "还未检测到 .NET 10 桌面运行时 (x64)。\n\n请确认已完成 Windows x64 桌面运行时的安装，然后重新检查。";
                    }
                    catch
                    {
                        MessageBox.Show(dialog, "无法确认 .NET 安装位置，请检查系统安装状态。", title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                };
                actions.Controls.Add(retry);
                actions.Controls.Add(cancel);
                body.Controls.Add(note);
                body.Controls.Add(download);
                body.Controls.Add(actions);
                dialog.Controls.Add(body);
                dialog.AcceptButton = retry;
                dialog.CancelButton = cancel;
                return dialog.ShowDialog() == DialogResult.OK;
            }
        }
        internal static int Perform(string[] args)
        {
            try
            {
                Package.Read();
                return SetupHandoffProbe.Execute(args, Install.Run, Install.Remove, Install.IsRegisteredUninstaller);
            }
            catch (Win32Exception ex) { return ex.NativeErrorCode == 1223 ? 1223 : 14; }
            catch (InvalidDataException) { return 15; }
            catch (PlatformNotSupportedException) { return 16; }
            catch { return 14; }
        }

        static int ExecuteUninstall(string[] args, string title)
        {
            int code = 14;
            using (var wait = new Form
            {
                Text = title,
                StartPosition = FormStartPosition.CenterScreen,
                ControlBox = false,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                ClientSize = new Size(390, 110),
                AutoScaleMode = AutoScaleMode.Dpi
            })
            {
                wait.Controls.Add(new Label
                {
                    Text = "正在保留配置并卸载 Winflux，请稍候…",
                    AutoSize = true,
                    Left = 24,
                    Top = 24
                });
                wait.Controls.Add(new ProgressBar { Style = ProgressBarStyle.Marquee, Left = 24, Width = 342, Top = 60 });
                wait.Shown += delegate
                {
                    var thread = new Thread(new ThreadStart(delegate
                    {
                        code = Perform(args);
                        wait.BeginInvoke(new Action(wait.Close));
                    }));
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.Start();
                };
                Application.Run(wait);
            }
            return code;
        }
        static int Finish(int code, bool remove, string title)
        {
            if (code == 1223)
                return code;
            if (remove && (code == 0 || code == 36))
            {
                try
                {
                    Install.RemoveLink();
                }
                catch
                {
                    MessageBox.Show("已卸载，开始菜单快捷方式未能移除。", title);
                    return 0;
                }
                MessageBox.Show("已卸载 Winflux，配置已保留。" + (code == 36 ? "\n重启电脑后将清理正在使用的卸载程序。" : ""), title);
                return 0;
            }
            MessageBox.Show(ErrorText(code) + "\n\n代码 " + code, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return code;
        }
        internal static string ErrorText(int code)
        {
            string message;
            switch (code)
            {
                case 14:
                    message = "无法验证安装授权。请用当前登录的管理员账号打开本机的完整安装包，授权时请勿切换账号。";
                    break;
                case 15:
                    message = "安装包校验失败，请重新获取完整安装包。";
                    break;
                case 16:
                    message = "需要 Windows 11 x64。";
                    break;
                case 20:
                    message = "检测到冲突的安装目录、服务或驱动。无法确认归属，未覆盖原有文件。";
                    break;
                case 21:
                    message = "无法确认 .NET 10 桌面运行时 (x64)。请检查安装位置并重新运行安装程序。";
                    break;
                case 22:
                    message = "无法准备受保护的安装文件。请检查安装目录和权限。";
                    break;
                case 23:
                    message = "后台服务未能启动或通过首次配置检查。";
                    break;
                case 24:
                    message = "安装未完成，部分文件或服务需要检查。为保护数据，已停止自动清理。";
                    break;
                case 25:
                    message = "未能恢复并核对原配置。配置备份已保留，请勿删除。";
                    break;
                case 26:
                    message = "无法写入或验证卸载程序。请检查磁盘空间、目录权限和安全软件记录。";
                    break;
                case 27:
                    message = "已安装，但无法自动打开。请直接运行以下程序。\n" + Install.Desktop;
                    break;
                case 28:
                    message = "无法在 Windows 中登记或核对卸载信息。请检查系统权限和安全软件记录。";
                    break;
                case 30:
                    message = "安装文件或账号不匹配。请用原账号和相同版本卸载。";
                    break;
                case 31:
                    message = "请先停止分流并退出 Winflux，然后再卸载。";
                    break;
                case 32:
                    message = "无法确认分流已停止，请打开 Winflux 检查状态。";
                    break;
                case 33:
                    message = "网络驱动正被使用或来源无法确认。请关闭相关程序后再试。";
                    break;
                case 34:
                    message = "无法完成卸载，请检查后台服务与配置目录。";
                    break;
                case 35:
                    message = "配置已保留，部分安装文件未能清理。";
                    break;
                case 37:
                    message = "无法验证本机保留的配置。请用原账号和相同版本重装。";
                    break;
                case 40:
                    message = "请停止代理并退出 Winflux，再重新打开安装包。";
                    break;
                case 41:
                    message = "更新未完成，已恢复并核对原版和配置。请检查文件占用及安全软件记录后重试。";
                    break;
                case 42:
                    message = "更新中断，无法确认恢复结果。请保留安装目录和升级备份，不要卸载或删除文件。";
                    break;
                case 45:
                    message = "无法准备更新文件，尚未替换原版。请检查磁盘空间、文件占用及安全软件记录。";
                    break;
                case 46:
                    message = "无法核对旧版、安装账号或文件完整性。请用原 Windows 账号运行匹配的新版安装包。";
                    break;
                case 47:
                    message = "无法确认代理已停止。请打开 Winflux 核查运行状态后重试，原版未被替换。";
                    break;
                case 48:
                    message = "无法使用这个安装位置。请选择本地磁盘上的新文件夹，或恢复默认位置。";
                    break;
                case 49:
                    message = "无法显示安装窗口，请检查 Windows 桌面环境。";
                    break;
                case 3010:
                    message = "请重启电脑，再次打开此安装包完成安装。";
                    break;
                default:
                    message = "安装意外中断。请检查 Windows 安装状态。";
                    break;
            }
            return message;
        }
    }
}
