using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Winflux.Setup
{
#if WINFLUX_SETUP
    // The setup host supplies the install callback; this class owns only the same-account OS handoff.
#else
    // Read-only probe. This binary cannot authorize or perform installation.
#endif
    internal static class SetupHandoffProbe
    {
        const string PipePrefix = "Winflux.Setup.Probe.";
#if WINFLUX_SETUP
        const string Manifest = PackagePins.Manifest;
        const string Broker = PackagePins.Broker;
        const string Driver = PackagePins.Driver;
#else
        const string Manifest = "67790BA291D78913B0D2C7F5EC4CA1DD7299D5BB440510B9B3CB2FC47F9A56D5";
        const string Broker = "F30D9229CEB724729FE12C4F64A961BCE0A2967AA02EAB5E04A97ACBACD629FB";
        const string Driver = "D9926B568D0C856C4F61C13063841D4C52B277D56E659925BF4600BA1A9352A4";
#endif
        const int IoTimeoutMs = 8000;
        static readonly Encoding WireText = new UTF8Encoding(false, true);

#if WINFLUX_SETUP
        internal static Action<int> OnProgress;
        internal static void Progress(int value)
        {
            if (OnProgress != null) OnProgress(value);
        }

        static string Destination()
        {
            return (Install.Existing ? "upgrade\n" + Install.Previous + "\n" : "install\n") + Install.Target;
        }

        internal static int Execute(string[] args, Func<string, int> install)
        {
            return Execute(args, install, null, null);
        }

        internal static int Execute(string[] args, Func<string, int> install, Func<string, int> uninstall)
        {
            return Execute(args, install, uninstall, null);
        }

        internal static int Execute(string[] args, Func<string, int> install, Func<string, int> uninstall,
            Func<string, bool> registeredUninstaller = null)
        {
            string action;
            bool worker;
            string operation = null;
            if (args != null && args.Length == 0) { action = "install"; worker = false; }
            else if (args != null && args.Length == 1 && args[0] == "--uninstall") { action = "uninstall"; worker = false; }
            else if (args != null && args.Length == 2 && args[0] == "--worker" && IsOperation(args[1])) { action = "install"; worker = true; operation = args[1]; }
            else if (args != null && args.Length == 2 && args[0] == "--uninstall-worker" && IsOperation(args[1])) { action = "uninstall"; worker = true; operation = args[1]; }
            else throw new InvalidDataException("Unexpected setup handoff arguments.");
            Func<string, int> callback = action == "install" ? install : uninstall;
            if (callback == null) throw new ArgumentNullException(action);
            RequirePlatform();
            using (var self = Process.GetCurrentProcess())
            {
                var token = Native.ReadEndpoint(self.Handle);
                if (!worker && action == "uninstall" && token.Elevated)
                {
                    RequireExecution(token);
                    CheckPackagePinStrings();
                    string imagePath = ImagePath();
                    ValidateRegisteredUninstallerImage(imagePath, Native.CurrentImagePath(),
                        (File.GetAttributes(imagePath) & FileAttributes.ReparsePoint) != 0);
                    return ExecuteRegisteredUninstall(worker, action, token, registeredUninstaller, callback);
                }
                if (!worker) return LaunchForAction(token, action);
                return WorkerForAction(token, operation, action, callback);
            }
        }

        internal static void CheckPackageBinding()
        {
            CheckPackagePinStrings();
            const string ownerSid = "S-1-5-21-100-200-300-1001";
            string operation = Guid.NewGuid().ToString("N");
            string setupImage = new string('D', 64);
            string request = BuildInstallRequest(operation, "install", "LAB", setupImage);
            var owner = new Endpoint(ownerSid, 1, 0x2000, false, false, true);
            var elevatedSameAccount = new Endpoint(ownerSid, 1, 0x3000, true, true, true);
            ValidateSetupBinding(owner, elevatedSameAccount, request, operation, "install", "LAB", setupImage);
            // Both a normal desktop and an already-elevated desktop can own an elevated installation.
            ValidateElevatedInstaller(elevatedSameAccount, owner);
            ValidateElevatedInstaller(elevatedSameAccount, elevatedSameAccount);
            Reject(delegate { ValidateElevatedInstaller(owner, owner); });
            Reject(delegate { ValidateElevatedInstaller(elevatedSameAccount, null); });
            Reject(delegate { ValidateElevatedInstaller(elevatedSameAccount, new Endpoint(ownerSid, 2, 0x2000, false, false, true)); });
            Reject(delegate { ValidateElevatedInstaller(new Endpoint(ownerSid, 1, 0x3000, true, false, true), owner); });
            Reject(delegate { ValidateElevatedInstaller(new Endpoint(ownerSid, 1, 0x3000, true, true, false), owner); });
            Reject(delegate { ValidateElevatedInstaller(new Endpoint(ownerSid, 0, 0x3000, true, true, true), owner); });
            Reject(delegate { RequireSetupInitiator(elevatedSameAccount, "uninstall"); });
            Reject(delegate { ValidateElevatedInstaller(elevatedSameAccount,
                new Endpoint("S-1-5-21-100-200-300-1002", 1, 0x2000, false, false, true)); });
            Reject(delegate
            {
                var otherAdministrator = new Endpoint("S-1-5-21-100-200-300-1002", 1, 0x3000, true, true, true);
                ValidateSetupBinding(owner, otherAdministrator, request, operation, "install", "LAB", setupImage);
            });
            ValidateActionBinding("install", "install");
            ValidateActionBinding("uninstall", "uninstall");
            var elevatedForUninstall = new Endpoint(ownerSid, 1, 0x3000, true, true, true);
            int uninstallCalled = 0;
            if (ExecuteRegisteredUninstall(false, "uninstall", elevatedForUninstall,
                delegate(string sid) { return sid == ownerSid; }, delegate(string sid) { uninstallCalled++; return 22; }) != 22 || uninstallCalled != 1)
                throw new InvalidOperationException("The registered uninstall policy did not call the matching uninstall callback.");
            Reject(delegate { ExecuteRegisteredUninstall(true, "uninstall", elevatedForUninstall, delegate { return true; }, delegate { return 22; }); });
            Reject(delegate { ExecuteRegisteredUninstall(false, "install", elevatedForUninstall, delegate { return true; }, delegate { return 22; }); });
            Reject(delegate { ExecuteRegisteredUninstall(false, "uninstall", elevatedForUninstall, null, delegate { return 22; }); });
            Reject(delegate { ExecuteRegisteredUninstall(false, "uninstall", elevatedForUninstall, delegate { return false; }, delegate { return 22; }); });
            ValidateRegisteredUninstallerImage(@"C:\Program Files\WinfluxSetup.exe", @"c:\program files\winfluxsetup.exe", false);
            Reject(delegate { ValidateRegisteredUninstallerImage(@"C:\Program Files\WinfluxSetup.exe", @"C:\Other\WinfluxSetup.exe", false); });
            Reject(delegate { ValidateRegisteredUninstallerImage(@"C:\Program Files\WinfluxSetup.exe", @"C:\Program Files\WinfluxSetup.exe", true); });
            Reject(delegate { ValidateSetupBinding(owner, new Endpoint(ownerSid, 2, 0x3000, true, true, true), request, operation, "install", "LAB", setupImage); });
            Reject(delegate { ValidateSetupBinding(owner, new Endpoint(ownerSid, 1, 0x2000, false, false, true), request, operation, "install", "LAB", setupImage); });
            Reject(delegate { ValidateSetupBinding(owner, elevatedSameAccount, request.Replace(Manifest, new string('A', 64)), operation, "install", "LAB", setupImage); });
            Reject(delegate { ValidateSetupBinding(owner, elevatedSameAccount, request.Replace(Broker, new string('B', 64)), operation, "install", "LAB", setupImage); });
            Reject(delegate { ValidateSetupBinding(owner, elevatedSameAccount, request.Replace(Driver, new string('C', 64)), operation, "install", "LAB", setupImage); });
            Reject(delegate { ValidateSetupBinding(owner, elevatedSameAccount, request.Replace(setupImage, new string('E', 64)), operation, "install", "LAB", setupImage); });
            Reject(delegate { ValidateSetupBinding(owner, elevatedSameAccount, request, operation, "install", "OTHER", setupImage); });
            string uninstallRequest = BuildInstallRequest(operation, "uninstall", "LAB", setupImage);
            Reject(delegate { ValidateSetupBinding(owner, elevatedSameAccount, uninstallRequest, operation, "install", "LAB", setupImage); });
            Reject(delegate { ValidateSetupBinding(owner, elevatedSameAccount, request, operation, "uninstall", "LAB", setupImage); });
            Reject(delegate { ValidateReceiptBinding(BuildInstallReceipt(operation, "uninstall", ownerSid, ownerSid, setupImage), operation, "install", ownerSid, ownerSid, setupImage); });
            Reject(delegate { ValidateContinueBinding(BuildInstallContinue(operation, "uninstall", ownerSid, "LAB", setupImage), operation, "install", ownerSid, "LAB", setupImage); });
        }

        static void ValidateElevatedInstaller(Endpoint installer, Endpoint desktop)
        {
            RequireExecution(installer);
            if (desktop == null || installer.Session != desktop.Session || installer.Sid != desktop.Sid)
                throw new UnauthorizedAccessException("The installer must belong to the interactive desktop account.");
            if (desktop.Elevated) RequireExecution(desktop);
            else RequireOwner(desktop);
        }

        static void RequireSetupInitiator(Endpoint owner, string action)
        {
            // An already-elevated launch has no lower-privilege parent to establish the owner.
            // Both ends of the handoff check the live desktop before the worker can write.
            if (action == "install" && owner.Elevated)
                ValidateElevatedInstaller(owner, Native.ReadDesktopOwner());
            else
                RequireOwner(owner);
        }

        static int LaunchForAction(Endpoint owner, string action)
        {
            RequireSetupInitiator(owner, action);
            CheckPackagePinStrings();
            string operation = Guid.NewGuid().ToString("N");
            string imagePath = ImagePath();
            if (!string.Equals(imagePath, Native.CurrentImagePath(), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("The setup assembly path differs from the OS process image.");
            if ((File.GetAttributes(imagePath) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("The setup image is reparse-backed.");
            using (var image = File.Open(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                string setupImage = Hash(image);
                string request = BuildInstallRequest(operation, action, Environment.MachineName, setupImage);
                using (var launcher = Process.GetCurrentProcess())
                using (var pipe = Native.Listen(PipePrefix + operation, owner.Sid, true))
                using (var child = Process.Start(new ProcessStartInfo
                {
                    FileName = imagePath,
                    Arguments = (action == "install" ? "--worker " : "--uninstall-worker ") + operation,
                    WorkingDirectory = Environment.SystemDirectory,
                    UseShellExecute = !owner.Elevated,
                    Verb = owner.Elevated ? "" : "runas"
                }))
                {
                    if (child == null) throw new IOException("Windows did not return the elevated process.");
                    Wait(pipe.WaitForConnectionAsync());
                    uint clientPid = Native.ClientPid(pipe.SafePipeHandle);
                    if (child.HasExited || clientPid != (uint)child.Id || Native.ServerPid(pipe.SafePipeHandle) != (uint)launcher.Id)
                        throw new UnauthorizedAccessException("The pipe endpoints are not the initiating and Windows-launched processes.");
                    using (var worker = Native.OpenPeerForToken(clientPid))
                    using (var workerImage = File.Open(Native.ImagePath(worker), FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        string workerPath = Native.ImagePath(worker);
                        if ((File.GetAttributes(workerPath) & FileAttributes.ReparsePoint) != 0 ||
                            !string.Equals(imagePath, workerPath, StringComparison.OrdinalIgnoreCase) || Hash(workerImage) != setupImage)
                            throw new UnauthorizedAccessException("The elevated worker image differs from the initiating setup image.");
                        var execution = Native.ReadEndpoint(worker.DangerousGetHandle());
                        ValidateSetupBinding(owner, execution, request, operation, action, Environment.MachineName, setupImage);
                        if (!Native.IsLive(worker) || Native.ClientPid(pipe.SafePipeHandle) != clientPid)
                            throw new UnauthorizedAccessException("The elevated pipe peer changed before the handoff.");
                        Send(pipe, request);
                        if (action == "install")
                        {
                            string choice = Destination();
                            Send(pipe, choice);
                            if (Receive(pipe) != choice)
                                throw new UnauthorizedAccessException("The worker did not confirm the installation location.");
                        }
                        ValidateReceiptBinding(Receive(pipe), operation, action, owner.Sid, owner.Sid, setupImage);
                        Send(pipe, BuildInstallContinue(operation, action, owner.Sid, Environment.MachineName, setupImage));
                    }
                    // The bounded pipe operations finish before install starts; installation itself has no handshake timeout.
                    if (action == "install")
                    {
                        // The authenticated worker owns the result. Progress is advisory only.
                        try
                        {
                            int value;
                            while ((value = pipe.ReadByte()) >= 0)
                                if (value > 0 && value < 100) Progress(value);
                        }
                        catch (IOException) { }
                    }
                    child.WaitForExit();
                    return child.ExitCode;
                }
            }
        }

        static int WorkerForAction(Endpoint execution, string operation, string action, Func<string, int> callback)
        {
            RequireExecution(execution);
            CheckPackagePinStrings();
            using (var pipe = new NamedPipeClientStream(".", PipePrefix + operation, PipeDirection.InOut,
                   PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                pipe.Connect(IoTimeoutMs);
                using (var current = Process.GetCurrentProcess())
                {
                    if (Native.ClientPid(pipe.SafePipeHandle) != (uint)current.Id)
                        throw new UnauthorizedAccessException("The current elevated process is not the pipe client endpoint.");
                }
                uint serverPid = Native.ServerPid(pipe.SafePipeHandle);
                using (var ownerProcess = Native.OpenPeerForToken(serverPid))
                using (var image = File.Open(ImagePath(), FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var ownerImage = File.Open(Native.ImagePath(ownerProcess), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    string imagePath = ImagePath();
                    if (!string.Equals(imagePath, Native.CurrentImagePath(), StringComparison.OrdinalIgnoreCase))
                        throw new UnauthorizedAccessException("The elevated assembly path differs from the OS process image.");
                    if ((File.GetAttributes(imagePath) & FileAttributes.ReparsePoint) != 0 ||
                        (File.GetAttributes(Native.ImagePath(ownerProcess)) & FileAttributes.ReparsePoint) != 0 ||
                        !string.Equals(imagePath, Native.ImagePath(ownerProcess), StringComparison.OrdinalIgnoreCase) || Hash(image) != Hash(ownerImage))
                        throw new UnauthorizedAccessException("The pipe server image is not the same setup image.");
                    string setupImage = Hash(image);
                    var owner = Native.ReadEndpoint(ownerProcess.DangerousGetHandle());
                    string request = Receive(pipe);
                    ValidateSetupBinding(owner, execution, request, operation, action, Environment.MachineName, setupImage);
                    if (!Native.IsLive(ownerProcess) || Native.ServerPid(pipe.SafePipeHandle) != serverPid)
                        throw new UnauthorizedAccessException("The initiating pipe peer changed before acknowledgement.");
                    if (action == "install")
                    {
                        string choice = Receive(pipe);
                        string prefix = Install.Existing ? "upgrade\n" + Install.Previous + "\n" : "install\n";
                        if (!choice.StartsWith(prefix, StringComparison.Ordinal)) throw new UnauthorizedAccessException();
                        Install.Target = AppRoute.Contracts.InstallLocation.Validate(choice.Substring(prefix.Length));
                        if (choice != Destination()) throw new UnauthorizedAccessException("Installation changed.");
                        Send(pipe, choice);
                    }
                    Send(pipe, BuildInstallReceipt(operation, action, owner.Sid, execution.Sid, setupImage));
                    string proceed = Receive(pipe);
                    ValidateContinueBinding(proceed, operation, action, owner.Sid, Environment.MachineName, setupImage);
                    owner = Native.ReadEndpoint(ownerProcess.DangerousGetHandle());
                    ValidateSetupBinding(owner, execution, request, operation, action, Environment.MachineName, setupImage);
                    if (!Native.IsLive(ownerProcess) || Native.ServerPid(pipe.SafePipeHandle) != serverPid || Native.ImagePath(ownerProcess) != imagePath)
                        throw new UnauthorizedAccessException("The initiating process changed before installation started.");
                    if (action == "install")
                        OnProgress = delegate(int value)
                        {
                            try { pipe.WriteByte((byte)value); }
                            catch (IOException) { OnProgress = null; }
                        };
                    try { return callback(owner.Sid); }
                    finally { OnProgress = null; }
                }
            }
        }

        static void ValidateSetupBinding(Endpoint owner, Endpoint execution, string request, string operation, string action, string machine, string setupImage)
        {
            RequireSetupInitiator(owner, action);
            RequireExecution(execution);
            CheckPackagePinStrings();
            if (owner.Sid != execution.Sid || owner.Session != execution.Session ||
                request != BuildInstallRequest(operation, action, machine, setupImage))
                throw new UnauthorizedAccessException("The same-account session, action, image, or package binding did not match.");
        }

        static string BuildInstallRequest(string operation, string action, string machine, string setupImage)
        {
            if (!IsOperation(operation) || !IsAction(action) || string.IsNullOrWhiteSpace(machine) || machine.Length > 63 ||
                machine.IndexOfAny(new[] { '\r', '\n' }) >= 0 || !IsDigest(setupImage))
                throw new InvalidDataException("Setup handoff identity is invalid.");
            return string.Join("\n", operation, action, machine.ToUpperInvariant(), Manifest, Broker, Driver, setupImage);
        }

        static string BuildInstallReceipt(string operation, string action, string ownerSid, string executionSid, string setupImage)
        {
            return string.Join("\n", operation, action, ownerSid, executionSid, Manifest, Broker, Driver, setupImage, action + "-ready");
        }

        static string BuildInstallContinue(string operation, string action, string ownerSid, string machine, string setupImage)
        {
            return string.Join("\n", operation, action, ownerSid, machine.ToUpperInvariant(), Manifest, Broker, Driver, setupImage, action + "-continue");
        }

        static void ValidateReceiptBinding(string receipt, string operation, string action, string ownerSid, string executionSid, string setupImage)
        {
            string[] fields = (receipt ?? "").Split('\n');
            if (fields.Length != 9 || receipt != BuildInstallReceipt(operation, action, ownerSid, executionSid, setupImage))
                throw new InvalidDataException("The elevated worker receipt did not bind the selected action, owner, image, and package pins.");
        }

        static void ValidateContinueBinding(string proceed, string operation, string action, string ownerSid, string machine, string setupImage)
        {
            if (proceed != BuildInstallContinue(operation, action, ownerSid, machine, setupImage))
                throw new UnauthorizedAccessException("The setup parent did not confirm this exact action handoff.");
        }

        static bool IsAction(string action) { return action == "install" || action == "uninstall"; }

        static int ExecuteRegisteredUninstall(bool worker, string action, Endpoint token,
            Func<string, bool> registeredUninstaller, Func<string, int> uninstall)
        {
            if (worker || action != "uninstall") throw new UnauthorizedAccessException("Only an elevated registered uninstall request may use this path.");
            RequireExecution(token);
            if (registeredUninstaller == null || uninstall == null || !registeredUninstaller(token.Sid))
                throw new UnauthorizedAccessException("The registered uninstall binding was not confirmed for this account.");
            return uninstall(token.Sid);
        }

        static void ValidateRegisteredUninstallerImage(string imagePath, string currentImagePath, bool reparse)
        {
            if (reparse || !string.Equals(imagePath, currentImagePath, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("The registered elevated uninstaller image is not the expected non-reparse setup image.");
        }

        static void ValidateActionBinding(string expected, string actual)
        {
            if (!IsAction(expected) || expected != actual)
                throw new UnauthorizedAccessException("The setup handoff action did not match the initiating action.");
        }

        static string Hash(Stream stream)
        {
            if (stream.CanSeek) stream.Position = 0;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        }

        static bool IsDigest(string value) { return Regex.IsMatch(value ?? "", @"\A[0-9A-Fa-f]{64}\z"); }

        static void CheckPackagePinStrings()
        {
            if (!IsDigest(Manifest) || !IsDigest(Broker) || !IsDigest(Driver))
                throw new InvalidDataException("Setup package pins are incomplete or malformed.");
        }
#endif

        [STAThread]
        static int Main(string[] args)
        {
            try
            {
                if (args.Length == 1 && args[0] == "--self-check")
                {
                    SelfCheck();
                    return 0;
                }

                RequirePlatform();
                using (var self = Process.GetCurrentProcess())
                {
                    var token = Native.ReadEndpoint(self.Handle);
                    if (args.Length == 0)
                        Launch(token, false);
                    else if (args.Length == 1 && args[0] == "--check-peer")
                        Launch(token, true);
                    else if (args.Length == 2 && args[0] == "--worker" && IsOperation(args[1]))
                        Worker(token, args[1], false);
                    else if (args.Length == 2 && args[0] == "--fixture-worker" && IsOperation(args[1]))
                        Worker(token, args[1], true);
                    else
                        throw new InvalidDataException("Unexpected probe arguments.");
                }
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("Winflux handoff probe stopped: " + e.Message);
                return 1;
            }
        }

        static void Launch(Endpoint owner, bool fixture)
        {
            RequireOwner(owner);
            string operation = Guid.NewGuid().ToString("N");
            string request = BuildRequest(operation, Environment.MachineName);
            using (File.Open(ImagePath(), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var pipe = Native.Listen(PipePrefix + operation, owner.Sid, !fixture))
            using (var child = Process.Start(new ProcessStartInfo
            {
                FileName = ImagePath(),
                Arguments = (fixture ? "--fixture-worker " : "--worker ") + operation,
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = !fixture,
                CreateNoWindow = fixture,
                Verb = fixture ? "" : "runas"
            }))
            {
                if (child == null)
                    throw new IOException("Windows did not return the elevated process.");
                Wait(pipe.WaitForConnectionAsync());
                if (child.HasExited || Native.ClientPid(pipe.SafePipeHandle) != (uint)child.Id)
                    throw new UnauthorizedAccessException("The connected worker is not the launched process returned by Windows.");

                Send(pipe, request);
                string[] receipt = Receive(pipe).Split('\n');
                if (receipt.Length != 5 || receipt[0] != operation || receipt[1] != owner.Sid ||
                    !IsOwnerSid(receipt[2]) || receipt[3] != Manifest || receipt[4] != (fixture ? "fixture" : "read-only"))
                    throw new InvalidDataException("The handoff receipt does not match this operation.");
                if (fixture)
                    Console.WriteLine("PASS: distinct OS processes, matched pipe peers and live initiating token. AuthorizationGranted=false");
                else
                    Console.WriteLine("OwnerSid={0}; ExecutionSid={1}; Manifest={2}; AuthorizationGranted=false",
                        receipt[1], receipt[2], receipt[3]);
            }
        }

        static void Worker(Endpoint execution, string operation, bool fixture)
        {
            if (fixture)
                RequireOwner(execution);
            else
                RequireExecution(execution);
            using (var pipe = new NamedPipeClientStream(".", PipePrefix + operation, PipeDirection.InOut,
                   PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                pipe.Connect(IoTimeoutMs);
                uint parentPid = Native.ServerPid(pipe.SafePipeHandle);
                using (var parent = Native.OpenPeer(parentPid))
                using (var image = File.Open(ImagePath(), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    string parentPath = Native.ImagePath(parent);
                    if ((File.GetAttributes(parentPath) & FileAttributes.ReparsePoint) != 0 ||
                        !string.Equals(ImagePath(), parentPath, StringComparison.OrdinalIgnoreCase))
                        throw new UnauthorizedAccessException("The pipe server is not this probe executable.");
                    var owner = Native.ReadEndpoint(parent.DangerousGetHandle());
                    string request = Receive(pipe);
                    if (fixture)
                    {
                        RequireOwner(owner);
                        if (owner.Sid != execution.Sid || owner.Session != execution.Session ||
                            request != BuildRequest(operation, Environment.MachineName))
                            throw new UnauthorizedAccessException("Unexpected fixture process identity or request.");
                    }
                    else
                        ValidateBinding(owner, execution, request, operation, Environment.MachineName);
                    if (!Native.IsLive(parent) || Native.ServerPid(pipe.SafePipeHandle) != parentPid)
                        throw new UnauthorizedAccessException("The initiating process changed or ended.");
                    Send(pipe, string.Join("\n", operation, owner.Sid, execution.Sid, Manifest, fixture ? "fixture" : "read-only"));
                }
            }
        }

        static void RequirePlatform()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                int build;
                if (key == null || (string)key.GetValue("InstallationType") != "Client" ||
                    !int.TryParse((string)key.GetValue("CurrentBuildNumber"), out build) || build < 22000)
                    throw new PlatformNotSupportedException("A positively identified Windows 11 x64 client is required.");
            }
        }

        static void RequireOwner(Endpoint owner)
        {
            if (!IsOwnerSid(owner.Sid) || owner.Session == 0 || !owner.NativeX64 ||
                owner.Elevated || owner.Integrity < 0x2000 || owner.Integrity >= 0x3000)
                throw new UnauthorizedAccessException("A non-elevated interactive Windows x64 owner is required.");
        }

        static void RequireExecution(Endpoint execution)
        {
            if (!IsOwnerSid(execution.Sid) || execution.Session == 0 || !execution.NativeX64 ||
                !execution.Elevated || !execution.Administrator || execution.Integrity < 0x3000)
                throw new UnauthorizedAccessException("An elevated interactive Windows x64 administrator is required.");
        }

        static void ValidateBinding(Endpoint owner, Endpoint execution, string request, string operation, string machine)
        {
            RequireOwner(owner);
            RequireExecution(execution);
            if (owner.Session != execution.Session || request != BuildRequest(operation, machine))
                throw new UnauthorizedAccessException("The initiating session or sealed package identity does not match.");
        }

        static bool IsOperation(string text)
        {
            return Regex.IsMatch(text ?? "", @"\A[0-9a-f]{32}\z");
        }
        static bool IsOwnerSid(string sid)
        {
            return Regex.IsMatch(sid ?? "", @"\AS-1-(?:5-21|12-1)-(?:[0-9]+-){3}[0-9]+\z");
        }
        static string BuildRequest(string operation, string machine)
        {
            if (!IsOperation(operation) || string.IsNullOrWhiteSpace(machine) || machine.Length > 63 ||
                machine.IndexOfAny(new[] { '\r', '\n' }) >= 0)
                throw new InvalidDataException("Bad binding request.");
            return string.Join("\n", operation, machine.ToUpperInvariant(), Manifest, Broker, Driver);
        }
        static string ImagePath()
        {
            return Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
        }

        static void Send(Stream stream, string text)
        {
            byte[] body = WireText.GetBytes(text);
            if (body.Length == 0 || body.Length > 512)
                throw new InvalidDataException("Frame length out of range.");
            byte[] frame = new byte[4 + body.Length];
            Array.Copy(BitConverter.GetBytes(body.Length), frame, 4);
            Array.Copy(body, 0, frame, 4, body.Length);
            Wait(stream.WriteAsync(frame, 0, frame.Length));
        }

        static string Receive(Stream stream)
        {
            var timer = Stopwatch.StartNew();
            var header = new byte[4];
            ReadExact(stream, header, timer);
            int size = BitConverter.ToInt32(header, 0);
            if (size < 1 || size > 512)
                throw new InvalidDataException("Frame length out of range.");
            var body = new byte[size];
            ReadExact(stream, body, timer);
            return WireText.GetString(body);
        }

        static void ReadExact(Stream stream, byte[] bytes, Stopwatch timer)
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                int remaining = IoTimeoutMs - (int)timer.ElapsedMilliseconds;
                if (remaining <= 0)
                    throw new TimeoutException("Timed out reading the handoff pipe.");
                Task<int> read = stream.ReadAsync(bytes, offset, bytes.Length - offset);
                Wait(read, remaining);
                if (read.Result == 0)
                    throw new EndOfStreamException("Handoff pipe closed early.");
                offset += read.Result;
            }
        }

        static void Wait(Task pending, int milliseconds = IoTimeoutMs)
        {
            if (!pending.Wait(milliseconds))
                throw new TimeoutException("Handoff pipe did not respond.");
        }

        static void SelfCheck()
        {
            string operation = Guid.NewGuid().ToString("N");
            string request = BuildRequest(operation, "LAB");
            var owner = new Endpoint("S-1-5-21-100-200-300-1001", 1, 0x2000, false, false, true);
            var execution = new Endpoint("S-1-5-21-100-200-300-1002", 1, 0x3000, true, true, true);
            ValidateBinding(owner, execution, request, operation, "LAB");
            ValidateBinding(owner, new Endpoint(owner.Sid, 1, 0x3000, true, true, true), request, operation, "LAB");
            Reject(delegate
            {
                ValidateBinding(execution, execution, request, operation, "LAB");
            });
            Reject(delegate
            {
                ValidateBinding(owner, owner, request, operation, "LAB");
            });
            Reject(delegate
            {
                ValidateBinding(owner, new Endpoint(execution.Sid, 1, 0x3000, true, false, true), request, operation, "LAB");
            });
            Reject(delegate
            {
                ValidateBinding(owner, new Endpoint(execution.Sid, 2, 0x3000, true, true, true), request, operation, "LAB");
            });
            Reject(delegate
            {
                ValidateBinding(owner, execution, request, operation, "OTHER");
            });
            Reject(delegate
            {
                ValidateBinding(owner, execution, request.Replace(Manifest, new string('A', 64)), operation, "LAB");
            });
            Reject(delegate
            {
                ValidateBinding(owner, execution, request.Replace(Broker, new string('B', 64)), operation, "LAB");
            });
            Reject(delegate
            {
                ValidateBinding(owner, execution, request.Replace(Driver, new string('C', 64)), operation, "LAB");
            });
            Reject(delegate
            {
                ValidateBinding(owner, execution, request + "\n" + execution.Sid, operation, "LAB");
            });
            Reject(delegate
            {
                ValidateBinding(owner, execution, request, new string('a', 32), "LAB");
            });

            // Run a real local kernel pipe, independently of the simulated identity cases.
            using (var self = Process.GetCurrentProcess())
            using (var pipe = Native.Listen(PipePrefix + operation, Native.ReadEndpoint(self.Handle).Sid, false))
            using (var client = new NamedPipeClientStream(".", PipePrefix + operation, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                var connection = pipe.WaitForConnectionAsync();
                client.Connect(IoTimeoutMs);
                Wait(connection);
                if (Native.ClientPid(pipe.SafePipeHandle) != (uint)self.Id ||
                    Native.ServerPid(client.SafePipeHandle) != (uint)self.Id)
                    throw new InvalidDataException("Kernel pipe peer IDs did not match.");
                Send(client, request);
                if (Receive(pipe) != request)
                    throw new IOException("Pipe request did not round-trip.");
                Send(pipe, "receipt");
                if (Receive(client) != "receipt")
                    throw new IOException("Pipe receipt did not round-trip.");
            }

            using (var invalid = new MemoryStream(BitConverter.GetBytes(513)))
                Reject(delegate
                {
                    Receive(invalid);
                });
            using (var truncated = new MemoryStream(BitConverter.GetBytes(32)))
                Reject(delegate
                {
                    Receive(truncated);
                });
            Console.WriteLine("PASS: same/different SID table, 12 rejected bindings/frames, and real local kernel pipe round-trip.");
        }

        static void Reject(Action action)
        {
            try
            {
                action();
            }
            catch (UnauthorizedAccessException) { return; }
            catch (InvalidDataException) { return; }
            catch (EndOfStreamException) { return; }
            throw new InvalidOperationException("An invalid handoff was accepted.");
        }
    }

    internal sealed class Endpoint
    {
        internal readonly string Sid;
        internal readonly uint Session, Integrity;
        internal readonly bool Elevated, Administrator, NativeX64;

        internal Endpoint(string sid, uint session, uint integrity, bool elevated, bool administrator, bool nativeX64)
        {
            Sid = sid;
            Session = session;
            Integrity = integrity;
            Elevated = elevated;
            Administrator = administrator;
            NativeX64 = nativeX64;
        }
    }

    internal static class Native
    {
        const uint QueryLimitedInformation = 0x1000, Synchronize = 0x100000;
        const int TokenSessionId = 12, TokenElevation = 20, TokenIntegrityLevel = 25;
        const ushort Amd64 = 0x8664;
        const uint PipeAccessDuplex = 3, FirstPipeInstance = 0x80000, Overlapped = 0x40000000;
        const uint RejectRemoteClients = 8;

#if WINFLUX_SETUP
        [DllImport("user32.dll")]
        static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        internal static Endpoint ReadDesktopOwner()
        {
            IntPtr window = GetShellWindow();
            uint pid, current;
            if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out pid) == 0 || pid == 0)
                throw new UnauthorizedAccessException("No interactive desktop.");
            using (var shell = OpenPeerForToken(pid))
            {
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                var desktop = ReadEndpoint(shell.DangerousGetHandle());
                if (!string.Equals(ImagePath(shell), explorer, StringComparison.OrdinalIgnoreCase) ||
                    GetShellWindow() != window || GetWindowThreadProcessId(window, out current) == 0 ||
                    current != pid || !IsLive(shell))
                    throw new UnauthorizedAccessException("The interactive desktop could not be verified.");
                return desktop;
            }
        }
#endif

        internal static Endpoint ReadEndpoint(IntPtr process)
        {
            ushort processMachine, nativeMachine;
            if (!IsWow64Process2(process, out processMachine, out nativeMachine))
                throw new Win32Exception();
            SafeAccessTokenHandle token;
            if (!OpenProcessToken(process, 8, out token))
                throw new Win32Exception();
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                bool elevated = UIntToken(token, TokenElevation) != 0;
                bool administrator = elevated && HasEnabledAdministrators(token);
                IntPtr buffer = TokenData(token, TokenIntegrityLevel);
                try
                {
                    var integritySid = new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
                    uint integrity = uint.Parse(integritySid.Substring(integritySid.LastIndexOf('-') + 1));
                    return new Endpoint(identity.User.Value, UIntToken(token, TokenSessionId), integrity, elevated,
                        administrator, processMachine == 0 && nativeMachine == Amd64);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }

        // IsInRole duplicates primary tokens. The peer check intentionally has TOKEN_QUERY only.
        static bool HasEnabledAdministrators(SafeAccessTokenHandle token)
        {
            const int TokenGroups = 2, Enabled = 4, DenyOnly = 16;
            int bytes;
            IntPtr data = TokenData(token, TokenGroups, out bytes);
            try
            {
                int count = Marshal.ReadInt32(data);
                int first = IntPtr.Size, stride = 2 * IntPtr.Size;
                if (count < 1 || count > (bytes - first) / stride)
                    return false;
                for (int i = 0; i < count; i++)
                {
                    int offset = first + i * stride;
                    int flags = Marshal.ReadInt32(data, offset + IntPtr.Size);
                    if ((flags & (Enabled | DenyOnly)) == Enabled &&
                        new SecurityIdentifier(Marshal.ReadIntPtr(data, offset)).IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
                        return true;
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(data); }
        }

        static uint UIntToken(SafeAccessTokenHandle token, int kind)
        {
            IntPtr data = TokenData(token, kind);
            try
            {
                return unchecked((uint)Marshal.ReadInt32(data));
            }
            finally { Marshal.FreeHGlobal(data); }
        }

        static IntPtr TokenData(SafeAccessTokenHandle token, int kind)
        {
            int length;
            return TokenData(token, kind, out length);
        }

        static IntPtr TokenData(SafeAccessTokenHandle token, int kind, out int length)
        {
            GetTokenInformation(token, kind, IntPtr.Zero, 0, out length);
            if (length < 4 || length > 65536)
                throw new Win32Exception();
            IntPtr buffer = Marshal.AllocHGlobal(length);
            if (GetTokenInformation(token, kind, buffer, length, out length))
                return buffer;
            int error = Marshal.GetLastWin32Error();
            Marshal.FreeHGlobal(buffer);
            throw new Win32Exception(error);
        }

        internal static NamedPipeServerStream Listen(string name, string owner, bool allowAdministrators)
        {
            string sddl = "D:P(A;;GA;;;" + new SecurityIdentifier(owner).Value + ")(A;;GA;;;SY)";
            if (allowAdministrators)
                sddl += "(A;;GRGW;;;BA)";
            IntPtr descriptor;
            uint length;
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out descriptor, out length))
                throw new Win32Exception();
            try
            {
                var attr = new SecurityAttributes { Length = Marshal.SizeOf(typeof(SecurityAttributes)), Descriptor = descriptor };
                var handle = CreateNamedPipe(@"\\.\pipe\" + name, PipeAccessDuplex | FirstPipeInstance | Overlapped,
                    RejectRemoteClients, 1, 4096, 4096, 0, ref attr);
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new Win32Exception(error);
                }
                try
                {
                    return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
                }
                catch { handle.Dispose(); throw; }
            }
            finally { LocalFree(descriptor); }
        }

        internal static SafeProcessHandle OpenPeer(uint pid)
        {
            var handle = OpenProcess(QueryLimitedInformation | Synchronize, false, pid);
            if (!handle.IsInvalid)
                return handle;
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        internal static SafeProcessHandle OpenPeerForToken(uint pid)
        {
            var handle = OpenProcess(QueryLimitedInformation | Synchronize, false, pid);
            if (!handle.IsInvalid)
                return handle;
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        internal static string ImagePath(SafeProcessHandle process)
        {
            var path = new StringBuilder(32768);
            int length = path.Capacity;
            if (!QueryFullProcessImageName(process, 0, path, ref length))
                throw new Win32Exception();
            return Path.GetFullPath(path.ToString());
        }

        internal static string CurrentImagePath()
        {
            using (var process = Process.GetCurrentProcess())
                return Path.GetFullPath(process.MainModule.FileName);
        }

        internal static bool IsLive(SafeProcessHandle process)
        {
            return WaitForSingleObject(process, 0) == 258;
        }

        internal static uint ClientPid(SafePipeHandle pipe)
        {
            uint pid;
            if (!GetNamedPipeClientProcessId(pipe, out pid) || pid == 0)
                throw new Win32Exception();
            return pid;
        }

        internal static uint ServerPid(SafePipeHandle pipe)
        {
            uint pid;
            if (!GetNamedPipeServerProcessId(pipe, out pid) || pid == 0)
                throw new Win32Exception();
            return pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SecurityAttributes
        {
            internal int Length;
            internal IntPtr Descriptor;
            internal int Inherit;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(SafeAccessTokenHandle token, int info, IntPtr data, int size, out int required);
        [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, out uint length);
        [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafePipeHandle CreateNamedPipe(string name, uint open, uint mode, uint instances, uint outgoing, uint incoming, uint timeout, ref SecurityAttributes attributes);
        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr memory);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);
        [DllImport("kernel32.dll")]
        static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    }
}
