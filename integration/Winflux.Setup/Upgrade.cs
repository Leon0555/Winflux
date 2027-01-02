using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;

namespace Winflux.Setup
{
    internal static partial class Install
    {
        const string CurrentVersion = PackagePins.Version;
        const string WpfManifest = "F9D51C4F87F71FD0BB696EC35A2C353404526C03A07F85E61FD88601B626FA9F";
        const string WpfPackage = "9180D411B3AC6E28F1ED340F4E01B353D03AE70D6C64DCC31D5BF96E55586A6A";
        const string WpfFallback = "93AE7D49511CDBD55091E82B0D83DCF64A74B64EA2A62915869811A056BFC7DD";
        const string AstryxManifest = "C77353D7E3B5A4D7D278ECCF6D096C3FBDEF3AF78CE53AB37A6DFB03E488D144";
        const string AstryxPackage = "D5184B2B7BF9A14F70F0EDBA94C1557D19DCCD0469B8BCD01E81F7102861F5AB";
        const string AstryxR2Package = "1CEC618EA5222C0C7B56DB244D35CF163CD4E4C7A8A4C67BEDA958529BD5C86F";
        const string Dec18R1Manifest = "4D5FE83A4E7B26809B12B292DA8F7F98C31CE467A5FB807FECBD9EE9E41EFDB0";
        const string Dec18R1Package = "C01A3E6321B0066D31F7EE3DD995B2D8066BBDF2305829AE6CA080BE79E2D196";
        const string Dec18R2Manifest = "DFCD9ACDA3DBF07BF3F9F047887FB10E2DD2BB0EC201193C55C355AF3FD9F864";
        const string Dec18R2Package = "D56DB2F773358E18D3CBA8B4B0C92D9E5CDFABD395D28A9D3FDC9E54A84E17B5";
        const string Dec18R3Manifest = "A632B80969FA7629BCF97D854C9FC4845D7D504A0E8671A149D2C93E78972493";
        const string Dec18R3Package = "C4F47E898635023B68BE5EE1594FA535F69375242AA414EF38E1EB70FD37B13D";
        const string Dec18R4Manifest = "DE8EAA5464D71AA795C14E9EA365E2E0C1424684D1F8CE5679557DBEE06D81D1";
        const string Dec18R4Package = "A72B7946A42D8F39822C4427ED7055AD28A5364CB3B3680AA2310523188EF70F";
        // The two RC1 distributions share a build number but have distinct payloads.
        const string Rc1Manifest = "57C3FE3E7D28AECCDA9ADFB3640F780FC28912616BA431B38ED897675BBEC0A5";
        const string Rc1Package = "DB2095EEF30BE3BDBFBF92F95A84F2A15924BE329E3927AB496E25E47E556065";
        const string Rc1LocalManifest = "0FA1BFDADF45FA156F0AB7AA579EC7D4651DCA59E8128E6799C63479CDF616D0";
        const string Rc1LocalPackage = "658B2E656DAD6A20BC1A93DB5EA53C2FCE37AFE5A3D0CFAA790122F91D14EA06";
        const string Rc2PreviewManifest = "1DBB43411926341EC6D2B12633BD5269503901CC4410C5A3B48C621B0F84FF52";
        const string Rc2PreviewPackage = "6B209E32553A6D73BC12FEDFDE9D18999186F0CF458B8F13E58706ECA087D370";

        const string Rc2Manifest = "5EDDB9F12765A257D3C6B5911B4501D5A74367E9AFD4EF4158985B4ABA63AFA9";
        const string Rc2Package = "713341787D01EFF98EA8A9A2C0F24F9473A3E1B95172BAFD8AEA98F6261BDC8E";
        const string Rc3Manifest = "03AAEF22D2FAA116E835664E2895C3879B61788EF32D603A2BE7672823963CBF";
        const string Rc3Package = "E9639C56CFF7E32083C016AEEB4C05B59659137445CF5E6AC8166293F1B2186E";
        const string Rc4Manifest = "4E16E9949BDBEDD8B77B584674EE73D1070CB19FA068BAA60A062F158508F56E";
        const string Rc4Package = "A5D2AC1906736E97331A882F575D3F291FF7FB79728F85A99FCBBFD7CDF5A007";
        const string Rc5FirstManifest = "CB4D5D3101F3F0677BAB0F4FFFB2C6EE378DAD0D3929B2FCA348E8540972F89E";
        const string Rc5FirstPackage = "D071111F89E3BB0CDD1A7B5C67DF621FF0D30414204CB7BB307E89F21215E1BE";

        const string Rc5FixManifest = "D1C19669BA4D6FF10EAAAD02F77C2A6E444F5BE78DC610C2442FF022469CC786";
        const string Rc5FixPackage = "59761FE260D3CEE40C515D090997F02CBD3E3741D2C2387D614B99227DF11DAA";

        const string Rc6Manifest = "1B898FF8094DC5C19C073A7DB946CB55E725594A38180987EE9EA136EACD2B54";
        const string Rc6Package = "E8CE25CB9AFFC4F393D4CD08C9955D7B30F82FF5009018F9378FBAD0D6607ABE";

        const string Stable100Manifest = "A1A79E058889CE956C99FED4EEE6C153F15AED14C8D363FADCB6F191D1F9B9F3";
        const string Stable100Package = "8261BE024480DEDBC8FCAE5DD9AA5506AE59E1CCF8B96B6EA4634EA493F59DAC";
        const string Preview110Manifest = "8D413865FE8D50D57F3ABF4D55F1B45B2F1E05245114E1E8B04BCC8550DDEC47";
        const string Preview110Package = "D1F7C25EEC196BDAF28F9560C21431230AFFF5907613F13E6EA957CED9F762C3";
        const string Preview110BManifest = "34889005C6D58481E79B96FD816D684A7453B3F661748838551A6650B7BD9A7D";
        const string Preview110BPackage = "561CBCA0D981421BB498C622D40D0730B73B6794ED9382C091CB83941E2E73D9";
        const string Preview110CManifest = "1427C892C07D8EE1B5B2858D60BD5C24FCD9C4862C8CE269532193620FE03175";
        const string Preview110CPackage = "86F6F4723B0DA018CA2F14BAE74E4D5CB30C599F5158EF0E8B61ABE61A70AF93";
        const string Preview110DManifest = "63FE64352C9C2BF5111F5798CA18D25E9AB342F734C48CEBFA0806EDBF927DEE";
        const string Preview110DPackage = "6BF66FB53B7982EE9A0CB86D77395770DB6BD42EA02C60B635D8FEC11FB3147A";
        const string Preview110EManifest = "27953659ED19379769A9BC1404D72D18CC2A7A84886D11C23ECFB8022203157D";
        const string Preview110EPackage = "0E7573CBD42868FBC371754F6712E52F2CB7E86BE56D8E1BA436BB15B397CB63";
        const string Preview110FManifest = "B71F4D92F1BF161034D4A6E847B52311FA61D745C7B583E14405B4C10D5F8FF3";
        const string Preview110FPackage = "F22B21113CFEBDD5D401FCB00D0E7E5B6EAD148A75B70C335A13E66728FF7D37";
        const string Preview110GManifest = "AA1A508B990E09AB9A2A0CEEB27A9B0FEAD71A64EE5C5B65D76B759BB2361D61";
        const string Preview110GPackage = "56F388193A2C6240F40733B46852DA4D09CFBB8469ADE114593389F709D413D5";
        const string Preview110HManifest = "8072F9CA726190B40D95869DC9A489616796467663275CB3BF95A942E044F9B7";
        const string Preview110HPackage = "410E634969B25D9CB81AD3C175CB923E1A14340FB61D00A1F925D81F29A6DE40";
        const string Preview110IManifest = "7C7A30687D9EAECC33B64350E92C8FB2B894D16ACB5CFA99F83DFC1161A70E81";
        const string Preview110IPackage = "5084D1CD85D36E665BC09E800A867F7BAAF429C9DA3249FE89A4E5C507D1DE42";
        // Last WebView2 build (2026.12.24.9).
        const string Final110Manifest = "146FBC53D98C376686F204DF5EB473A1F0CEF067F13BAA65BF144C0DE703B110";
        const string Final110Package = "88F7B96D1D9C4BD10C03B2E5EBECC83311386A2E11CF2EA2B27FBDB4D9F03652";
        // First self-use Electron build (2026.12.24.10).
        const string Preview200Manifest = "E10D650E4EC7C2208B3DBF84E774A0EC4A7E32FC82E930953905877DDDD61DF4";
        const string Preview200Package = "DB1CA7071031F18A291B7FF939FF5BF5C3821742EB6A2835F6B779863310154E";
        // Last build caching the complete installer and using AppRoute.Desktop.exe.
        const string Preview200BManifest = "D95FCED3AC16239BF5E69433AF15493A38AFA724F867549C7DBC5BB100F3BD5C";
        const string Preview200BPackage = "93B4749D452FABBDE790952296F4B734B75F6764D93B4561C1F2B98804D818CC";
        // 2026.12.24.12 caches the maintenance executable, not the full installer.
        const string Preview200CManifest = "0C20931706719784B1721A7CE703A4559F9B06F8B759DB079B8A4E8C8E9B92E3";
        const string Preview200CMaintenance = "EB2E40C63973C6DA360044DB945D55F02129D2ED2CB7CC9180A336D9B5ABE52B";
        // 2026.12.24.13, the last preview before the public 2.0.0 build.
        const string Preview200DManifest = "568B44249871CB77A4C9C674CA12560AE827E14B4FA49A88DFFF56DAC896372F";
        const string Preview200DMaintenance = "B383B1F195271DAEEEBF35CA919A0EF85F6497817F3399A33257FD6D869897AC";
        // Public 2.0.0, build 2026.12.24.14.
        const string Release200Manifest = "CD61327D373176A06D91364DCEEBA45AA75745125AC7D2E8EFC1EFEB80DCF1A0";
        const string Release200Maintenance = "7C57F458E58CCF1EEAE9815C5320428414B6BF1033AB00B40D891785283DB605";

        // Bind each supported predecessor to both its complete payload and its cached installer.
        // A saved configuration receipt alone is not authority to overwrite an installation.
        static bool CanUpgrade(string manifest, string cache)
        {
            return (manifest == WpfManifest && (cache == WpfPackage || cache == WpfFallback)) ||
                (manifest == AstryxManifest && (cache == AstryxPackage || cache == AstryxR2Package)) ||
                (manifest == Dec18R1Manifest && cache == Dec18R1Package) ||
                (manifest == Dec18R2Manifest && cache == Dec18R2Package) ||
                (manifest == Dec18R3Manifest && cache == Dec18R3Package) ||
                (manifest == Dec18R4Manifest && cache == Dec18R4Package) ||
                (manifest == Rc1Manifest && cache == Rc1Package) ||
                (manifest == Rc1LocalManifest && cache == Rc1LocalPackage) ||
                (manifest == Rc2PreviewManifest && cache == Rc2PreviewPackage) ||
                (manifest == Rc2Manifest && cache == Rc2Package) ||
                (manifest == Rc3Manifest && cache == Rc3Package) ||
                (manifest == Rc4Manifest && cache == Rc4Package) ||
                (manifest == Rc5FirstManifest && cache == Rc5FirstPackage) ||
                (manifest == Rc5FixManifest && cache == Rc5FixPackage) ||
                (manifest == Rc6Manifest && cache == Rc6Package) ||
                (manifest == Stable100Manifest && cache == Stable100Package) ||
                (manifest == Preview110Manifest && cache == Preview110Package) ||
                (manifest == Preview110BManifest && cache == Preview110BPackage) ||
                (manifest == Preview110CManifest && cache == Preview110CPackage) ||
                (manifest == Preview110DManifest && cache == Preview110DPackage) ||
                (manifest == Preview110EManifest && cache == Preview110EPackage) ||
                (manifest == Preview110FManifest && cache == Preview110FPackage) ||
                (manifest == Preview110GManifest && cache == Preview110GPackage) ||
                (manifest == Preview110HManifest && cache == Preview110HPackage) ||
                (manifest == Preview110IManifest && cache == Preview110IPackage) ||
                (manifest == Final110Manifest && cache == Final110Package) ||
                (manifest == Preview200Manifest && cache == Preview200Package) ||
                (manifest == Preview200BManifest && cache == Preview200BPackage) ||
                (manifest == Preview200CManifest && cache == Preview200CMaintenance) ||
                (manifest == Preview200DManifest && cache == Preview200DMaintenance) ||
                (manifest == Release200Manifest && cache == Release200Maintenance);
        }
        static void CheckUpgradePolicy()
        {
            Require(CanUpgrade(Release200Manifest, Release200Maintenance) &&
                !CanUpgrade(Release200Manifest, Preview200DMaintenance) && !CanUpgrade(Preview200DManifest, Release200Maintenance) &&
                !CanUpgrade(Release200Manifest, "6F631ACE9B4B0C928697B3A2258F7CCF6E78C5836633CCB3477EE6F4F4B9B0CA"));
            Require(CanUpgrade(Preview200DManifest, Preview200DMaintenance) &&
                !CanUpgrade(Preview200DManifest, Preview200CMaintenance) && !CanUpgrade(Preview200CManifest, Preview200DMaintenance) &&
                !CanUpgrade(Preview200DManifest, "51E29FF712D9CCA01E20F4165D60DD3422CBD9276D04362389BFF2F4EAB382B0"));
            Require(CanUpgrade(Preview200CManifest, Preview200CMaintenance) &&
                !CanUpgrade(Preview200CManifest, Preview200BPackage) && !CanUpgrade(Preview200BManifest, Preview200CMaintenance) &&
                !CanUpgrade(Preview200CManifest, "2B83495425190864A3D47FB551FDCABBD488C2CD778FB8D695B43C0C3991E96B"));
            Require(CanUpgrade(Preview200BManifest, Preview200BPackage) && !CanUpgrade(Preview200BManifest, Preview200Package) &&
                !CanUpgrade(Preview200Manifest, Preview200BPackage) && !CanUpgrade(Preview200BManifest, new string('0', 64)));
            Require(CanUpgrade(Preview200Manifest, Preview200Package) && !CanUpgrade(Preview200Manifest, Final110Package) &&
                !CanUpgrade(Final110Manifest, Preview200Package) && !CanUpgrade(Preview200Manifest, new string('0', 64)));
            Require(CanUpgrade(Final110Manifest, Final110Package) && !CanUpgrade(Final110Manifest, Preview110IPackage) &&
                !CanUpgrade(Preview110IManifest, Final110Package) && !CanUpgrade(Final110Manifest, new string('0', 64)));
            Require(CanUpgrade(Preview110IManifest, Preview110IPackage) && !CanUpgrade(Preview110IManifest, Preview110HPackage) &&
                !CanUpgrade(Preview110HManifest, Preview110IPackage) && !CanUpgrade(Preview110IManifest, new string('0', 64)));
            Require(CanUpgrade(Preview110HManifest, Preview110HPackage) && !CanUpgrade(Preview110HManifest, Preview110GPackage) &&
                !CanUpgrade(Preview110GManifest, Preview110HPackage) && !CanUpgrade(Preview110HManifest, new string('0', 64)));
            Require(CanUpgrade(Preview110GManifest, Preview110GPackage) && !CanUpgrade(Preview110GManifest, Preview110FPackage) &&
                !CanUpgrade(Preview110FManifest, Preview110GPackage) && !CanUpgrade(Preview110GManifest, new string('0', 64)));
            Require(CanUpgrade(Preview110FManifest, Preview110FPackage) && !CanUpgrade(Preview110FManifest, Preview110EPackage) &&
                !CanUpgrade(Preview110EManifest, Preview110FPackage) && !CanUpgrade(Preview110FManifest, new string('0', 64)));
            Require(CanUpgrade(Preview110EManifest, Preview110EPackage) && !CanUpgrade(Preview110EManifest, Preview110DPackage) &&
                !CanUpgrade(Preview110DManifest, Preview110EPackage) && !CanUpgrade(Preview110EManifest, new string('0', 64)));
            Require(CanUpgrade(Preview110DManifest, Preview110DPackage) && !CanUpgrade(Preview110DManifest, Preview110CPackage) &&
                !CanUpgrade(Preview110CManifest, Preview110DPackage) && !CanUpgrade(Preview110DManifest, new string('0', 64)));
            Require(CanUpgrade(Preview110CManifest, Preview110CPackage) && !CanUpgrade(Preview110CManifest, Preview110BPackage) &&
                !CanUpgrade(Preview110BManifest, Preview110CPackage) && !CanUpgrade(Preview110CManifest, new string('0', 64)));
            Require(CanUpgrade(Preview110BManifest, Preview110BPackage) && !CanUpgrade(Preview110BManifest, Preview110Package) &&
                !CanUpgrade(Preview110Manifest, Preview110BPackage) && !CanUpgrade(Preview110BManifest, new string('0', 64)));
            Require(CanUpgrade(Preview110Manifest, Preview110Package) && !CanUpgrade(Preview110Manifest, Stable100Package) &&
                !CanUpgrade(Stable100Manifest, Preview110Package) && !CanUpgrade(Preview110Manifest, new string('0', 64)));
            Require(CanUpgrade(Stable100Manifest, Stable100Package) && !CanUpgrade(Stable100Manifest, Rc6Package) &&
                !CanUpgrade(Rc6Manifest, Stable100Package) && !CanUpgrade(Stable100Manifest, new string('0', 64)));
            Require(CanUpgrade(Rc6Manifest, Rc6Package) && !CanUpgrade(Rc6Manifest, Rc5FixPackage) &&
                !CanUpgrade(Rc5FixManifest, Rc6Package) && !CanUpgrade(Rc6Manifest, new string('0', 64)) &&
                CanUpgrade(Rc5FixManifest, Rc5FixPackage) && !CanUpgrade(Rc5FirstManifest, Rc5FixPackage) &&
                CanUpgrade(WpfManifest, WpfPackage) && CanUpgrade(AstryxManifest, AstryxPackage) &&
                CanUpgrade(AstryxManifest, AstryxR2Package) && CanUpgrade(WpfManifest, WpfFallback) &&
                CanUpgrade(Dec18R1Manifest, Dec18R1Package) &&
                CanUpgrade(Dec18R2Manifest, Dec18R2Package) &&
                CanUpgrade(Dec18R3Manifest, Dec18R3Package) &&
                CanUpgrade(Dec18R4Manifest, Dec18R4Package) &&
                CanUpgrade(Rc1Manifest, Rc1Package) && CanUpgrade(Rc1LocalManifest, Rc1LocalPackage) &&
                CanUpgrade(Rc2PreviewManifest, Rc2PreviewPackage) && CanUpgrade(Rc2Manifest, Rc2Package) &&
                CanUpgrade(Rc3Manifest, Rc3Package) && !CanUpgrade(Rc3Manifest, Rc2Package) &&
                CanUpgrade(Rc4Manifest, Rc4Package) && !CanUpgrade(Rc4Manifest, Rc3Package) &&
                CanUpgrade(Rc5FirstManifest, Rc5FirstPackage) && !CanUpgrade(Rc5FirstManifest, Rc4Package) &&
                !CanUpgrade(Rc4Manifest, Rc5FirstPackage) && !CanUpgrade(Rc5FirstManifest, new string('0', 64)) &&
                !CanUpgrade(Rc3Manifest, Rc4Package) && !CanUpgrade(Rc4Manifest, new string('0', 64)) &&
                !CanUpgrade(Rc2Manifest, Rc3Package) && !CanUpgrade(Rc3Manifest, new string('0', 64)) &&
                !CanUpgrade(Rc2PreviewManifest, Rc2Package) && !CanUpgrade(Rc2Manifest, Rc2PreviewPackage) &&
                !CanUpgrade(Rc2Manifest, new string('0', 64)) &&
                !CanUpgrade(Rc2PreviewManifest, Rc1Package) && !CanUpgrade(Rc1LocalManifest, Rc2PreviewPackage) &&
                !CanUpgrade(Rc1Manifest, Rc1LocalPackage) && !CanUpgrade(Rc1LocalManifest, Rc1Package) &&
                !CanUpgrade(Rc1Manifest, Dec18R4Package) && !CanUpgrade(Dec18R4Manifest, Rc1Package) &&
                !CanUpgrade(Dec18R4Manifest, Dec18R3Package) && !CanUpgrade(Dec18R3Manifest, Dec18R4Package) &&
                !CanUpgrade(Dec18R4Manifest, new string('0', 64)) &&
                !CanUpgrade(Dec18R3Manifest, Dec18R2Package) && !CanUpgrade(Dec18R2Manifest, Dec18R3Package) &&
                !CanUpgrade(Dec18R3Manifest, new string('0', 64)) &&
                !CanUpgrade(Dec18R1Manifest, Dec18R2Package) && !CanUpgrade(Dec18R2Manifest, Dec18R1Package) &&
                !CanUpgrade(Dec18R2Manifest, new string('0', 64)) &&
                !CanUpgrade(AstryxManifest, Dec18R1Package) && !CanUpgrade(Dec18R1Manifest, AstryxR2Package) &&
                !CanUpgrade(Dec18R1Manifest, new string('0', 64)) &&
                !CanUpgrade(WpfManifest, AstryxPackage) && !CanUpgrade(WpfManifest, AstryxR2Package) &&
                !CanUpgrade(AstryxManifest, WpfPackage) && !CanUpgrade(AstryxManifest, new string('0', 64)));
            var state = new Dictionary<string, object> { { "state", "Stopped" }, { "applyPhase", "None" } };
            Require(Inactive(state));
            state["applyOperationId"] = "pending";
            Require(!Inactive(state));
            state["applyOperationId"] = null;
            state["state"] = "Running";
            Require(!Inactive(state));
        }
        internal static bool DesktopOpen()
        {
            foreach (string name in new[] { "Winflux", "AppRoute.Desktop", "Winflux.UI" })
            {
                var processes = Process.GetProcessesByName(name);
                foreach (var process in processes)
                    process.Dispose();
                if (processes.Length != 0) return true;
            }
            return false;
        }
        // A launcher hint only. The worker still validates the entire installation and its owner.
        internal static bool MayBeCurrent()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(Apps))
                    return key != null && (string)key.GetValue("Manifest") == PackagePins.Manifest &&
                        (string)key.GetValue("CacheHash") == PackagePins.Maintenance;
            }
            catch
            {
                return false;
            }
        }
        static FileStream LockRegistration()
        {
            Inventory(Gate, new[] { "registration.lock" }, true);
            var guard = File.Open(Path.Combine(Gate, "registration.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (guard.Length == 0)
                return guard;
            guard.Dispose();
            throw new InvalidDataException();
        }
        static void CheckServices()
        {
            using (var keys = Registry.LocalMachine.OpenSubKey(Services.TrimEnd('\\')))
                Require(!keys.GetSubKeyNames().Any(n => Conflict(n) && n != Service && n != "WinDivert"));
            Require(BrokerPresent());
            DriverPresent(); // Absent or owned by this installation. Never unload or re-register it.
        }

        // The registered uninstaller stays at its original, protected location.
        sealed class Change
        {
            internal readonly string Path, Before, After, Backup, Staged;
            internal Change(string path, string before, string after, string dir)
            {
                Path = path;
                Before = before;
                After = after;
                string name = System.IO.Path.GetFileName(path);
                Backup = System.IO.Path.Combine(dir, "old-" + name);
                Staged = System.IO.Path.Combine(dir, "new-" + name);
            }
            internal void Stage(Stream input)
            {
                if (Before != null)
                    using (var old = File.OpenRead(Path))
                        Write(Backup, old, Public, Before);
                if (After != null)
                    Write(Staged, input, Public, After);
            }
            internal void Clean()
            {
                File.Delete(Staged);
                File.Delete(Backup);
                File.Delete(Staged + ".displaced");
                File.Delete(Backup + ".displaced");
            }
            internal void Apply(bool reverse)
            {
                string source = reverse ? Backup : Staged;
                string expected = reverse ? After : Before, desired = reverse ? Before : After;
                string current = null;
                if (File.Exists(Path))
                {
                    Protected(Path, false, false);
                    current = Digest(Path);
                }
                else
                    Require(!Directory.Exists(Path));
                if (current == desired)
                    return; // A failed switch may have changed just a prefix.
                Require(current == expected || (reverse && current == null));
                if (desired == null)
                {
                    File.Delete(Path);
                    return;
                }
                Protected(source, false, false);
                Require(Digest(source) == desired);
                if (current == null)
                    File.Move(source, Path);
                else
                {
                    // A mapped image can leave a ~RF temporary copy beside the destination.
                    // Keep that file in our private work area on both install and rollback.
                    string displaced = source + ".displaced";
                    Require(!File.Exists(displaced) && !Directory.Exists(displaced));
                    File.Replace(source, Path, displaced);
                }
            }
        }

        sealed class UpgradeSession
        {
            readonly string owner;
            readonly Dictionary<string, string> next;
            readonly bool oldSplit = Split;
            readonly NewLayout layout = new NewLayout();
            readonly DirectoryLease priorLease = new DirectoryLease();
            readonly bool reuseClient = Split && !Same(Previous, DefaultRoot) && Same(Previous, Target);
            readonly List<Change> clientChanges = new List<Change>();
            string clientWork;
            UiPayload parkedUi;
            Change replacement;
            bool moved, redirected;
            string oldTree;
            readonly string work = Path.Combine(PF, "WinfluxUpgrade-" + Guid.NewGuid().ToString("N"));
            Dictionary<string, string> prior;
            string cache, oldHash, newHash, oldVersion, oldLauncher, dbHash, saved;
            bool created, wasRunning, stopping, editing, registered, started;
            internal UpgradeSession(string sid, Dictionary<string, string> files)
            {
                owner = sid;
                next = files;
            }

            bool Identify()
            {
                string manifest, displayIcon;
                using (var key = Registry.LocalMachine.OpenSubKey(Apps))
                {
                    Require(key != null && (string)key.GetValue("InstallLocation") == Previous &&
                        (string)key.GetValue("DisplayName") == "Winflux");
                    displayIcon = (string)key.GetValue("DisplayIcon");
                    manifest = (string)key.GetValue("Manifest");
                    oldHash = (string)key.GetValue("CacheHash");
                    oldVersion = (string)key.GetValue("DisplayVersion");
                }
                newHash = PackagePins.Maintenance;
                bool same = manifest == PackagePins.Manifest && oldHash == newHash;
                Require(same || CanUpgrade(manifest, oldHash));
                cache = Registered(owner, manifest);
                Require(cache != null && Digest(cache) == oldHash);
                Protected(Root, true, false);
                string path = Path.Combine(Root, "SHA256SUMS");
                Protected(path, false, false);
                using (var stream = File.OpenRead(path))
                    prior = Package.ReadManifest(stream, manifest);
                prior.Add("SHA256SUMS", manifest);
                oldLauncher = LauncherPath(Previous, prior);
                Require(displayIcon == oldLauncher);
                Require(prior["WinDivert64.sys"] == next["WinDivert64.sys"] && prior["WinDivert.dll"] == next["WinDivert.dll"]);
                if (oldSplit && !Same(Previous, DefaultRoot))
                {
                    priorLease.HoldParents(Previous);
                    priorLease.Hold(Previous);
                }
                ValidateTree(owner, prior);
                return same && Same(Target, Previous);
            }


            // Retain the old service tree and rollback copies until the new broker is verified.
            void Prepare()
            {
                TrustedParents(work);
                FreshDirectory(work, Private);
                created = true;
                replacement = new Change(cache, oldHash, newHash, work);
                using (var input = Package.Open(Package.Uninstaller)) replacement.Stage(input);
                if (!reuseClient) return;

                // File.Replace requires the same volume. Keep the registered directory
                // pinned and its inventory intact while staging in a private sibling.
                string folder = Path.Combine(Path.GetDirectoryName(Previous), "WinfluxClient-" + Guid.NewGuid().ToString("N"));
                FreshDirectory(folder, Private);
                priorLease.Hold(folder);
                Protected(folder, true, true);
                clientWork = folder;
                foreach (string name in prior.Keys.Union(next.Keys).Where(ForClient))
                {
                    string before, after;
                    prior.TryGetValue(name, out before);
                    next.TryGetValue(name, out after);
                    if (before == after) continue;
                    var change = new Change(Path.Combine(Previous, name), before, after, clientWork);
                    clientChanges.Add(change);
                    using (var input = after == null ? null : Package.Open(name))
                        change.Stage(input);
                }
            }

            void SwitchLayout(UiPayload installedUi)
            {
                StopDriver();
                string home = oldSplit ? DefaultRoot : Previous;
                oldTree = home + ".previous-" + Guid.NewGuid().ToString("N");
                TrustedParents(home);
                Directory.Move(home, oldTree);
                moved = true;
                string previousDb = Path.Combine(oldSplit ? Path.Combine(oldTree,"Service") : oldTree, "runtime", "experiment.db");
                Require(Digest(previousDb) == dbHash);
                // With a custom client on the same path, the old UI is outside
                // oldTree. Keep it intact in the pinned same-volume sibling.
                if (reuseClient && installedUi != null)
                {
                    UiPayload.MoveTree(Previous, clientWork);
                    parkedUi = installedUi;
                }
                Split = Switching = true;
                layout.Create(owner, next, previousDb, dbHash, reuseClient);
                foreach (var change in clientChanges) change.Apply(false);
                replacement.Apply(false);
                RegisterVersion(false);
                if (!oldSplit)
                {
                    SetServiceCommand();
                    redirected = true;
                }
            }

            static void SetServiceCommand()
            {
                var manager = OpenSCManager(null, null, 1);
                if (manager == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
                try
                {
                    var svc = OpenService(manager, Service, 2);
                    if (svc == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
                    try
                    {
                        ExpectBroker(false);
                        if (!ChangeServiceConfig(svc, uint.MaxValue, uint.MaxValue, uint.MaxValue,
                                Command, null, IntPtr.Zero, null, null, null, null))
                            throw new System.ComponentModel.Win32Exception();
                    }
                    finally { CloseServiceHandle(svc); }
                }
                finally { CloseServiceHandle(manager); }
            }

            [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
            static extern bool ChangeServiceConfig(IntPtr service, uint type, uint start, uint error, string binary,
                string group, IntPtr tag, string dependencies, string account, string password, string name);
            void RegisterVersion(bool reverse)
            {
                using (var key = Registry.LocalMachine.OpenSubKey(Apps, true))
                {
                    Require(key != null && (string)key.GetValue("OwnerSid") == owner &&
                        CacheName((string)key.GetValue("CacheId")) == cache &&
                        (string)key.GetValue("UninstallString") == "\"" + cache + "\" --uninstall");
                    Require((string)key.GetValue("Manifest") == prior["SHA256SUMS"] ||
                        (reverse && (string)key.GetValue("Manifest") == PackagePins.Manifest));
                    Require((string)key.GetValue("CacheHash") == oldHash ||
                        (reverse && (string)key.GetValue("CacheHash") == newHash));
                    registered = true;
                    key.SetValue("InstallLocation", Client);
                    key.SetValue("DisplayIcon", reverse ? oldLauncher : Desktop);
                    if (Split) key.SetValue("ServiceRoot", Root);
                    else key.DeleteValue("ServiceRoot", false);
                    key.SetValue("Manifest", reverse ? prior["SHA256SUMS"] : PackagePins.Manifest);
                    key.SetValue("CacheHash", reverse ? oldHash : newHash);
                    if (reverse && oldVersion == null)
                        key.DeleteValue("DisplayVersion", false);
                    else
                        key.SetValue("DisplayVersion", reverse ? oldVersion : CurrentVersion);
                    key.Flush();
                }
            }
            void Verify(bool reverse)
            {
                var files = reverse ? prior : next;
                ValidateTree(owner, files);
                CheckServices();
                Require(Registered(owner, files["SHA256SUMS"]) == cache && Digest(cache) == (reverse ? oldHash : newHash));
                using (var key = Registry.LocalMachine.OpenSubKey(Apps))
                    Require((string)key.GetValue("DisplayVersion") == (reverse ? oldVersion : CurrentVersion) &&
                        (string)key.GetValue("DisplayIcon") == LauncherPath(Client, files));
                Require(CheckStopped(owner) == saved);
                if (dbHash != null)
                    Require(Digest(Db) == dbHash);
            }

            static void ExpectBroker(bool running)
            {
                using (var svc = new ServiceController(Service))
                    Require(svc.Status == (running ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped));
            }
            void StartBroker()
            {
                // The broker takes registration.lock itself on startup. Never wait for it under that lock.
                Require(BrokerPresent());
                using (var svc = new ServiceController(Service))
                {
                    if (svc.Status == ServiceControllerStatus.Stopped)
                        svc.Start();
                    svc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(40));
                    Require(svc.Status == ServiceControllerStatus.Running);
                }
            }
            void StopBroker(ServiceController svc)
            {
                if (svc.Status == ServiceControllerStatus.Running)
                {
                    Require(svc.DependentServices.Length == 0 && !DesktopOpen() && CheckStopped(owner) == saved);
                    svc.Stop();
                }
                svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(25));
                Require(svc.Status == ServiceControllerStatus.Stopped && CheckStopped(owner) == saved);
            }

            void Restore()
            {
                using (var guard = LockRegistration())
                {
                    Require(!DesktopOpen());
                    if (started)
                    {
                        Require(BrokerPresent());
                        using (var svc = new ServiceController(Service))
                        {
                            if (svc.Status == ServiceControllerStatus.Running) StopBroker(svc);
                            else svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(25));
                        }
                    }
                    if (editing)
                    {
                        ExpectBroker(false);
                        if (moved)
                        {
                            for (int i = clientChanges.Count - 1; i >= 0; i--)
                                clientChanges[i].Apply(true);
                            try { layout.Undo(true); }
                            finally
                            {
                                Switching = false;
                                Split = oldSplit;
                            }
                            if (parkedUi != null)
                            {
                                parkedUi.VerifyTree(clientWork, (path, dir) => Protected(path, dir, false));
                                UiPayload.MoveTree(clientWork, Previous);
                                parkedUi = null;
                            }
                            Directory.Move(oldTree, oldSplit ? DefaultRoot : Previous);
                            moved = false;
                            if (redirected) SetServiceCommand();
                            replacement.Apply(true);
                            if (registered) RegisterVersion(true);
                        }
                    }
                    Verify(true);
                }
                if (stopping) StartBroker();
                Verify(true);
                ExpectBroker(wasRunning);
            }

            void Clean()
            {
                if (!created) return;
                if (moved)
                {
                    string broker = oldSplit ? Path.Combine(oldTree, "Service") : oldTree;
                    string drivers = oldSplit ? Path.Combine(oldTree, "Driver") : oldTree;
                    string client = oldSplit && !Same(Previous, DefaultRoot) ? Previous : oldTree;
                    var paths = PayloadPaths(prior, client, broker, drivers, oldSplit)
                        .Where(path => !reuseClient || !Same(Path.GetDirectoryName(path), client)).ToArray();
                    foreach (var path in paths)
                    {
                        Protected(path, false, false);
                        Require(Digest(path) == prior[Path.GetFileName(path)]);
                    }
                    string db = Path.Combine(broker, "runtime", "experiment.db");
                    Require(Digest(db) == dbHash && Digest(Db) == dbHash);
                    if (!reuseClient && prior.ContainsKey(UiPayload.Manifest)) CheckUi(client, prior).DeleteTree(client);
                    foreach (var path in paths) File.Delete(path);
                    File.Delete(Path.Combine(broker, ".winflux-install-owner.json"));
                    File.Delete(Path.Combine(broker, "owner-config.json"));
                    File.Delete(db);
                    Directory.Delete(Path.GetDirectoryName(db), false);
                    if (oldSplit)
                    {
                        Directory.Delete(broker, false);
                        Directory.Delete(drivers, false);
                        if (!reuseClient && !Same(client, oldTree))
                        {
                            priorLease.Release();
                            Directory.Delete(client, false);
                        }
                    }
                    Directory.Delete(oldTree, false);
                }
                Protected(work, true, true);
                if (clientWork != null)
                {
                    Protected(clientWork, true, true);
                    if (parkedUi != null)
                    {
                        parkedUi.VerifyTree(clientWork, (path, dir) => Protected(path, dir, false));
                        parkedUi.DeleteTree(clientWork);
                    }
                    foreach (var change in clientChanges) change.Clean();
                    priorLease.Release();
                    Directory.Delete(clientWork, false);
                }
                if (replacement != null) replacement.Clean();
                Directory.Delete(work, false);
            }
            internal int Run()
            {
                int code = 46;
                bool keep = false;
                try
                {
                    using (var guard = LockRegistration())
                    {
                        CheckServices();
                        if (Identify())
                            return 43;
                        if (DesktopOpen())
                            return 40;
                        code = 47;
                        saved = CheckStopped(owner);
                        code = 21;
                        int runtime = PrepareRuntime();
                        if (runtime != 0)
                            return runtime;
                        code = 45;
                        // Detect a reader of the registered uninstaller before stopping a
                        // healthy service. This opens the existing file without changing it.
                        using (File.Open(cache, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        {
                        }
                        SetupHandoffProbe.Progress(30);
                        Prepare();
                        SetupHandoffProbe.Progress(46);
                        // Recheck after staging. Keep the executable closed to new launches while
                        // confirming the original broker is inactive and stopping the Windows service.
                        if (DesktopOpen())
                            return 40;
                        using (File.Open(oldLauncher, FileMode.Open, FileAccess.Read, FileShare.None))
                        using (var svc = new ServiceController(Service))
                        {
                            CheckServices();
                            Require(svc.Status == ServiceControllerStatus.Running || svc.Status == ServiceControllerStatus.Stopped);
                            code = 47;
                            Require(CheckStopped(owner) == saved);
                            wasRunning = svc.Status == ServiceControllerStatus.Running;
                            if (wasRunning)
                            {
                                stopping = true;
                                StopBroker(svc);
                            }
                        }
                        code = 45;
                        Require(!DesktopOpen() && Registered(owner, prior["SHA256SUMS"]) == cache);
                        var installedUi = ValidateTree(owner, prior);
                        Require(CheckStopped(owner) == saved);
                        dbHash = Digest(Db);
                        editing = true;
                        SetupHandoffProbe.Progress(58);
                        SwitchLayout(installedUi);
                        SetupHandoffProbe.Progress(72);
                        Verify(false);
                    }
                    if (stopping || !wasRunning)
                    {
                        started = true;
                        StartBroker();
                    }
                    Verify(false);
                    ExpectBroker(true);
                    SetupHandoffProbe.Progress(91);
                }
                catch
                {
                    if (!editing && !stopping)
                        return code;
                    try
                    {
                        Restore();
                        return 41;
                    }
                    catch
                    {
                        keep = true;
                        return 42;
                    }
                }
                finally
                {
                    if (!keep && created)
                        try
                        {
                            Clean();
                            created = false;
                        }
                        catch { }
                    layout.Dispose();
                    priorLease.Dispose();
                }
                return created ? 44 : 39;
            }
        }
        static int Upgrade(string owner, Dictionary<string, string> files)
        {
            return new UpgradeSession(owner, files).Run();
        }
    }
}
