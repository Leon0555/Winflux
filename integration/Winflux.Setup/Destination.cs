using System;
using System.IO;
using System.Text;
using System.Security.AccessControl;
using System.Runtime.InteropServices;
using AppRoute.Contracts;
using Microsoft.Win32;

namespace Winflux.Setup
{
    internal static partial class Install
    {
        internal static bool Existing { get; private set; }

        internal static void SelectInstallation()
        {
            string prior = InstallLocation.Registered();
            Existing = prior.Length != 0;
            Previous = prior;
            using (var key = Registry.LocalMachine.OpenSubKey(Apps))
            {
                Split = !Existing || (key != null && key.GetValue("ServiceRoot") != null);
                if (Existing && Split) Require((string)key.GetValue("ServiceRoot") == InstallLocation.Expected());
            }
            Target = Existing && !Same(prior, Path.Combine(PF, "WinfluxExperimental")) ? prior : DefaultRoot;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint QueryDosDevice(string name, StringBuilder buffer, int size);

        // Choosing a drive is shorthand for its Winflux subfolder. Never pass
        // a bare volume to the elevated installer or accept drive-relative paths.
        internal static string InputPath(string value)
        {
            if (value.Length == 3 && value[1] == ':' && value[2] == '\\')
                return Path.Combine(value, "Winflux");
            return value.TrimEnd('\\');
        }

        // A new target is always a fresh leaf. Never take ownership of an existing folder.
        internal static string ValidateDestination(string value)
        {
            string path = InstallLocation.Validate(value);
            if (Same(path, DefaultRoot)) path = DefaultRoot;
            else if (Same(path, Previous)) path = Previous;
            var device = new StringBuilder(1024);
            if (QueryDosDevice(path.Substring(0, 2), device, device.Capacity) == 0 ||
                !device.ToString().StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
                throw new DriveNotFoundException();
            var drive = new DriveInfo(path.Substring(0, 3));
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
                throw new DriveNotFoundException();
            foreach (var blocked in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.CommonApplicationData })
            {
                string directory = Environment.GetFolderPath(blocked);
                if (path.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException();
            }
            if (Same(path, Previous) || (Split && Existing && Same(path, DefaultRoot))) return path;
            foreach (string system in new[] { DefaultRoot, Gate, Saved, Previous })
                if (system.Length > 0 && (path.StartsWith(system + "\\", StringComparison.OrdinalIgnoreCase)
                    || system.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase))) throw new DestinationOccupiedException();
            if (Directory.Exists(path) || File.Exists(path) ||
                string.Equals(path, Saved, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, Path.Combine(PF, "WinfluxExperimental"), StringComparison.OrdinalIgnoreCase))
                throw new DestinationOccupiedException();
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new DirectoryNotFoundException();
            using (var lease = new DirectoryLease()) lease.HoldParents(path);
            return path;
        }

        sealed class DestinationOccupiedException : IOException { }

        internal static string DestinationError(Exception error)
        {
            if (error is InvalidDataException || error is ArgumentException)
                return @"请填写完整路径，例如 D:\Winflux。";
            if (error is DriveNotFoundException)
                return "请选择本机固定 NTFS 磁盘。";
            if (error is DestinationOccupiedException)
                return "这个位置已被占用或保留，请换一个新文件夹名。";
            if (error is DirectoryNotFoundException)
                return "找不到上级文件夹。请用「浏览」选择已有目录。";
            if (error is UnauthorizedAccessException)
                return "无法安全访问上级目录，请选择其他本地文件夹。";
            return "无法检查这个位置，请选择其他本地目录。";
        }

        internal static string Alternative(string value)
        {
            try
            {
                string path = InstallLocation.Validate(InputPath(value));
                string other = Path.Combine(Path.GetPathRoot(path), "Winflux");
                if (!path.Equals(other, StringComparison.OrdinalIgnoreCase)) return ValidateDestination(other);
            }
            catch (Exception) { /* No usable same-drive suggestion. */ }
            return "";
        }

        static void VerifyDestination()
        {
            string current = InstallLocation.Registered();
            if (current != Previous || (Existing && !Directory.Exists(Root))) throw new InvalidDataException();
            Require(ValidateDestination(Target) == Target);
        }

        static void CheckLocations()
        {
            Require(InputPath(@"D:\") == @"D:\Winflux" && InputPath(@"D:\Program Files\Winflux\") == @"D:\Program Files\Winflux");
            Require(!InstallLocation.AllowsAncestorReplacement(@"D:\", FileSystemRights.Modify));
            Require(InstallLocation.AllowsAncestorReplacement(@"D:\Program Files", FileSystemRights.Modify));
            foreach (var right in new[] { FileSystemRights.DeleteSubdirectoriesAndFiles,
                FileSystemRights.ChangePermissions, FileSystemRights.TakeOwnership })
                Require(InstallLocation.AllowsAncestorReplacement(@"D:\", right));
            foreach (string path in new[] { DefaultRoot, @"D:\Apps\Winflux", @"E:\应用程序\Winflux" })
                Require(InstallLocation.Validate(path) == path);
            foreach (string path in new[] { @"C:\", @"D:app", @"\share\app", @"\\server\share\app",
                @"D:\A\..\B", @"C:\x\.", @"C:\NUL.exe", @"C:\a:b", @"C:\name ", @"C:\%TEMP%\app",
                "C:\\foo\nbar", @"\\?\C:\foo", "D:\\" + new string('a', 170) })
            {
                try { InstallLocation.Validate(path); throw new InvalidOperationException(); }
                catch (InvalidDataException) { }
            }
        }
    }
}
