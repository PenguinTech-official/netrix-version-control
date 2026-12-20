using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;

namespace Netrix.Devices.Biometrics;

public sealed record ZkSdkStatus(bool Installed, string? Path, string? Version, string Summary);

/// <summary>
/// Finds and installs ZKTeco's standalone SDK (zkemkeeper, 32-bit COM).
/// Netrix does not ship the SDK files: they are fetched from ZKTeco's own GitHub repository, pinned to one commit and
/// checked by SHA-256, or taken from a folder the user chooses (for example a newer SDK from a dealer).
/// Files go to a Netrix folder only administrators can change, not System32, so other ZKTeco software is left alone.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ZkSdk
{
    public const string ProgId = "zkemkeeper.ZKEM";
    public const string OfficialVersion = "6.2.4.11";
    public const string OfficialSource = "https://github.com/ZKTeco/Standalone-SDK";
    private const string Commit = "5d490fea35a9f8548feb7c739a10e86bc8ce8944";
    private const string Folder = "Communication%20Protocol%20SDK(32Bit%20Ver6.2.4.11)/sdk";

    /// <summary>File name → SHA-256 of ZKTeco's official 32-bit SDK at <see cref="Commit"/>.</summary>
    internal static readonly IReadOnlyDictionary<string, string> OfficialFiles = new Dictionary<string, string>
    {
        ["commpro.dll"] = "4d574b6268a7f8478b189de83d66a2467fb65cdda60113d75aa8f236a34b10fd",
        ["comms.dll"] = "cbb6b257d89d787662b0bb1d94fb63b19d26681095d771229be68a426c53c2ff",
        ["plcommpro.dll"] = "042855e5409ad48f399fdb0b0fd50f737fad04f31a21205e2a61087ae8117df2",
        ["plcomms.dll"] = "2fea08225edb6169138dea938e7d8aebd88d54ba7a4767d4076abf70c879efc4",
        ["plrscagent.dll"] = "ba0dd7b6a7684f698ca120aa7f1dadf5c063c21929b05acc7a052766dac2755c",
        ["plrscomm.dll"] = "3a984350c94a68385fe4864a0f872d89b5d8a07aa1ef4dd5f378e6643d4835f6",
        ["pltcpcomm.dll"] = "d7af6d2b1c64e0b2d9dc366d5ecd4f92f85d06de51102903f3886087c4f5d2c7",
        ["rscagent.dll"] = "f4c4dae04630cdb0117192bfef300a9553ab00964ea804babfdc9bea1c6764de",
        ["rscomm.dll"] = "12d4393ad481dd70c7b0b12e4021952c8ad51624059c9d5f421707d865595429",
        ["tcpcomm.dll"] = "1a082e01885e3ca67c858bcfbabf5191cc5b85b77e374edc5596478af2d53167",
        ["usbcomm.dll"] = "0f523f2333d2e01cbbba31544bf2a2d3a57e1d9ad5642d2f47f1b1d5d53a6d89",
        ["zkemkeeper.dll"] = "134d58586597746c788c37997d0ff64056bfac97e6cc73ca29a5a004eccd47b5",
        ["zkemsdk.dll"] = "0c94035aa1a50f83069e77d8d9ee393a1e40f4e81824bcbb20ae775d8e587a40",
    };

    /// <summary>True when the folder holds exactly ZKTeco's official files (every hash matches).</summary>
    public static bool IsOfficialCopy(string folder)
    {
        if (!Directory.Exists(folder)) return false;
        foreach (var (name, hash) in OfficialFiles)
        {
            var file = System.IO.Path.Combine(folder, name);
            if (!File.Exists(file)) return false;
            using var stream = File.OpenRead(file);
            if (!string.Equals(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream)), hash, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public static string InstallRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Netrix", "ZKSDK");

    /// <summary>Is zkemkeeper registered for 32-bit programs, and does its DLL exist?</summary>
    public static ZkSdkStatus Detect()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry32);
        using var progId = root.OpenSubKey(ProgId + @"\CLSID");
        if (progId?.GetValue(null) is not string clsid)
            return new ZkSdkStatus(false, null, null, "ZKTeco SDK not installed");
        using var server = root.OpenSubKey($@"CLSID\{clsid}\InprocServer32");
        var path = server?.GetValue(null) as string;
        if (path is null || !File.Exists(path))
            return new ZkSdkStatus(false, path, null, "ZKTeco SDK is registered but its files are missing");
        var version = FileVersionInfo.GetVersionInfo(path).FileVersion?.Replace(", ", ".");
        var owner = path.StartsWith(InstallRoot, StringComparison.OrdinalIgnoreCase) ? "installed by Netrix" : $"from {System.IO.Path.GetDirectoryName(path)}";
        return new ZkSdkStatus(true, path, version, $"ZKTeco SDK {version} ({owner})");
    }

    public static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Downloads the official SDK files into <paramref name="folder"/> and checks every hash.</summary>
    public static async Task DownloadOfficialAsync(HttpClient http, string folder, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        foreach (var (name, hash) in OfficialFiles)
        {
            progress?.Report($"Downloading {name}…");
            var url = $"https://raw.githubusercontent.com/ZKTeco/Standalone-SDK/{Commit}/{Folder}/{name}";
            var bytes = await http.GetByteArrayAsync(url, ct);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), hash, StringComparison.Ordinal))
                throw new InvalidDataException($"{name} from GitHub doesn't match the expected file. Nothing was installed.");
            await File.WriteAllBytesAsync(Path.Combine(folder, name), bytes, ct);
        }
    }

    /// <summary>
    /// Copies the 32-bit SDK from <paramref name="sourceFolder"/> (or a subfolder) into the Netrix SDK folder and registers it.
    /// Needs administrator rights. Returns the registered zkemkeeper.dll path.
    /// </summary>
    public static string Install(string sourceFolder, IProgress<string>? progress = null)
    {
        if (!IsAdministrator()) throw new UnauthorizedAccessException("Installing the ZKTeco SDK needs Netrix to run as Administrator.");
        var source = FindSdkFolder(sourceFolder)
            ?? throw new FileNotFoundException("No 32-bit zkemkeeper.dll was found in that folder. Choose the folder of the ZKTeco Standalone SDK.");
        var version = FileVersionInfo.GetVersionInfo(Path.Combine(source, "zkemkeeper.dll")).FileVersion?.Replace(", ", ".") ?? "unknown";
        var target = Path.Combine(InstallRoot, version);

        progress?.Report($"Copying SDK {version}…");
        CreateLockedFolder(InstallRoot);
        Directory.CreateDirectory(target);
        foreach (var dll in Directory.EnumerateFiles(source, "*.dll"))
        {
            if (!IsPe32(dll)) continue; // skip 64-bit or non-PE files
            File.Copy(dll, Path.Combine(target, Path.GetFileName(dll)), overwrite: true);
        }

        var keeper = Path.Combine(target, "zkemkeeper.dll");
        progress?.Report("Registering zkemkeeper…");
        var regsvr = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "regsvr32.exe");
        using var p = Process.Start(new ProcessStartInfo(regsvr, $"/s \"{keeper}\"") { UseShellExecute = false, CreateNoWindow = true })!;
        if (!p.WaitForExit(30_000) || p.ExitCode != 0)
            throw new InvalidOperationException($"Windows could not register zkemkeeper.dll (regsvr32 exit code {(p.HasExited ? p.ExitCode : -1)}).");

        var status = Detect();
        if (!status.Installed) throw new InvalidOperationException("The SDK was registered but Windows doesn't report it. Try again as Administrator.");
        return keeper;
    }

    /// <summary>The folder (this one or below) holding a 32-bit zkemkeeper.dll.</summary>
    internal static string? FindSdkFolder(string folder)
    {
        if (!Directory.Exists(folder)) return null;
        return Directory.EnumerateFiles(folder, "zkemkeeper.dll", SearchOption.AllDirectories)
            .Where(IsPe32)
            .OrderByDescending(f => FileVersionInfo.GetVersionInfo(f).FileVersion)
            .Select(Path.GetDirectoryName)
            .FirstOrDefault();
    }

    /// <summary>True for a 32-bit x86 PE file (machine 0x014C).</summary>
    internal static bool IsPe32(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D) return false;
            fs.Position = 0x3C;
            var pe = br.ReadInt32();
            if (pe <= 0 || pe + 6 > fs.Length) return false;
            fs.Position = pe;
            return br.ReadUInt32() == 0x00004550 && br.ReadUInt16() == 0x014C;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Folder that only Administrators and SYSTEM can change (stops DLL planting); users can read and run.</summary>
    private static void CreateLockedFolder(string path)
    {
        var dir = Directory.CreateDirectory(path);
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, all, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(sec);
    }
}
