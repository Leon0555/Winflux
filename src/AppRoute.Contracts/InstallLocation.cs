using System;
using System.IO;
using System.Security.AccessControl;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AppRoute.Contracts
{
    // Compiled into setup too. A user preference or a command line must never select
    // a service image. Both clients still validate the actual image and its ACL.
#if !WINFLUX_SETUP
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    public static class InstallLocation
    {
        // DELETE applies to the object itself. A drive root cannot be renamed
        // away, but DELETE_CHILD on that root can still remove our directory.
        public static bool AllowsAncestorReplacement(string directory, FileSystemRights granted)
        {
            const FileSystemRights unsafeRights = FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            bool driveRoot = directory.Length == 3 && directory[1] == ':' && directory[2] == '\\' &&
                ((directory[0] >= 'A' && directory[0] <= 'Z') || (directory[0] >= 'a' && directory[0] <= 'z'));
            return (granted & unsafeRights) != 0 || (!driveRoot && (granted & FileSystemRights.Delete) != 0);
        }

        public const string Registration = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Winflux";

        public static string Registered()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Registration))
            {
                if (key == null) return "";
                if (key.GetValueKind("InstallLocation") != RegistryValueKind.String)
                    throw new InvalidDataException("Invalid installation record.");
                return Validate(Convert.ToString(key.GetValue("InstallLocation")) ?? "");
            }
        }

        // The caller-selected desktop folder must never select privileged code.
        public static string SystemRoot
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Winflux"); }
        }
        public static string DriverRoot { get { return Path.Combine(SystemRoot, "Driver"); } }
        public static string Expected() { return Path.Combine(SystemRoot, "Service"); }

        public static bool DesktopOnly(string name)
        {
            return name == "Winflux.exe" || name.StartsWith("AppRoute.Desktop.", StringComparison.Ordinal) ||
                name.StartsWith("Microsoft.Web.WebView2.", StringComparison.Ordinal) ||
                name == "WebView2Loader.dll" || name == "Winflux.ico" || name == "Notices.txt";
        }

        public static bool DriverFile(string name)
        {
            return name == "WinDivert.dll" || name == "WinDivert64.sys" || name == "WinDivert-LICENSE.txt";
        }

        public static string Validate(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > 160 ||
                !Regex.IsMatch(path, @"\A[A-Za-z]:\\") || path.IndexOf(':', 2) >= 0 ||
                path.IndexOf('/') >= 0 || path.IndexOf('%') >= 0)
                throw new InvalidDataException("Invalid local path.");
            foreach (string part in path.Substring(3).Split('\\'))
            {
                if (part.Length == 0 || part.Trim() != part || part.EndsWith(".", StringComparison.Ordinal) ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    Regex.IsMatch(part, @"\A(?:CON|NUL|PRN|AUX|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new InvalidDataException("Invalid folder name.");
            }
            if (!string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Noncanonical path.");
            return path;
        }
    }
}
