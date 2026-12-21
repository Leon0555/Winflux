using System;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using AppRoute.Contracts;

namespace Winflux.Setup
{
    internal static partial class Install
    {
        internal static bool Existing { get; private set; }

        internal static void SelectInstallation()
        {
            string prior = InstallLocation.Registered();
            Existing = prior.Length != 0;
            Root = Existing ? prior : DefaultRoot;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint QueryDosDevice(string name, StringBuilder buffer, int size);

        // A new target is always a fresh leaf. Never take ownership of an existing folder.
        internal static string ValidateDestination(string value)
        {
            string path = InstallLocation.Validate(value);
            if (Existing)
            {
                if (path != Root) throw new InvalidDataException();
                return path;
            }
            var device = new StringBuilder(1024);
            if (QueryDosDevice(path.Substring(0, 2), device, device.Capacity) == 0 ||
                !device.ToString().StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
                throw new IOException();
            var drive = new DriveInfo(path.Substring(0, 3));
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
                throw new IOException();
            foreach (var blocked in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.CommonApplicationData })
            {
                string directory = Environment.GetFolderPath(blocked);
                if (path.StartsWith(directory + "\\", StringComparison.OrdinalIgnoreCase)) throw new IOException();
            }
            if (Directory.Exists(path) || File.Exists(path) ||
                string.Equals(path, Saved, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, Path.Combine(PF, "WinfluxExperimental"), StringComparison.OrdinalIgnoreCase))
                throw new IOException();
            TrustedParents(path);
            return path;
        }

        static void VerifyDestination()
        {
            string current = InstallLocation.Registered();
            if (Existing ? current != Root || !Directory.Exists(Root) : current.Length != 0)
                throw new InvalidDataException();
            ValidateDestination(Root);
        }

        static void CheckLocations()
        {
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
