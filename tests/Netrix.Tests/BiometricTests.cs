using System.Text.Json.Nodes;
using Netrix.Devices.Biometrics;
using Netrix.Devices.Cameras;
using Xunit;

namespace Netrix.Tests;

/// <summary>Stands in for the zkemkeeper helper: answers by operation name and records calls.</summary>
internal sealed class FakeZk : IZkChannel
{
    private readonly Dictionary<string, Func<JsonObject?, JsonNode?>> _ops = [];
    public List<(string Op, JsonObject? Args)> Calls { get; } = [];
    public bool Disposed { get; private set; }

    public FakeZk On(string op, Func<JsonObject?, JsonNode?> reply)
    {
        _ops[op] = reply;
        return this;
    }

    public FakeZk On(string op, string json) => On(op, _ => JsonNode.Parse(json));

    public static FakeZk Standard() => new FakeZk()
        .On("connect", "{}")
        .On("info", """
            {"serial":"CQUJ201960123","productCode":"X990","deviceName":"X990","firmware":"Ver 6.60 Apr 28 2020","platform":"ZMM220_TFT",
             "mac":"00:17:61:12:34:56","vendor":"ZKTeco Inc.","oemVendor":"eSSL","fpVersion":"10","faceVersion":null,"faceOn":"0",
             "counts":{"users":42,"admins":2,"fingerprints":80,"logs":15230,"userCapacity":3000,"fingerprintCapacity":3000,"logCapacity":100000}}
            """);

    public Task<JsonNode?> CallAsync(string op, JsonObject? args, TimeSpan timeout, CancellationToken ct = default)
    {
        Calls.Add((op, args?.DeepClone().AsObject()));
        if (!_ops.TryGetValue(op, out var reply)) throw new ZkCallException("Unknown operation: " + op, 0);
        return Task.FromResult(reply(args));
    }

    public void Dispose() => Disposed = true;
}

public class ZkDeviceTests
{
    private static Task<bool> Reachable(string h, int p, CancellationToken ct) => Task.FromResult(true);

    private static Task<ZkDevice> Connect(FakeZk zk, int commKey = 0) =>
        ZkDevice.ConnectAsync(zk, "192.168.1.201", 4370, commKey, reachable: Reachable);

    [Fact]
    public async Task Connect_reads_identity_and_counts()
    {
        var zk = FakeZk.Standard();
        await using var d = await Connect(zk, commKey: 1234);

        Assert.Equal(1234, zk.Calls[0].Args!["commKey"]!.GetValue<int>());
        Assert.Equal("X990", d.Info!.Model);
        Assert.Equal("eSSL", d.Info.Brand);
        Assert.Equal("00:17:61:12:34:56", d.Info.MacAddress);
        Assert.Equal(42, d.Info.Counts.Users);
        Assert.Equal(15230, d.Info.Counts.Logs);
        Assert.Null(d.Info.Counts.Faces);
        Assert.False(d.Info.HasFace);
    }

    [Fact]
    public async Task Unreachable_host_fails_fast_without_calling_the_sdk()
    {
        var zk = FakeZk.Standard();
        var ex = await Assert.ThrowsAsync<DeviceException>(() =>
            ZkDevice.ConnectAsync(zk, "10.9.9.9", 4370, 0, reachable: (_, _, _) => Task.FromResult(false)));
        Assert.Contains("doesn't answer", ex.Message);
        Assert.Empty(zk.Calls);
        Assert.True(zk.Disposed);
    }

    [Fact]
    public async Task Refused_connection_explains_comm_key_and_other_software()
    {
        var zk = new FakeZk().On("connect", _ => throw new ZkCallException("Could not connect.", -7));
        var ex = await Assert.ThrowsAsync<DeviceException>(() => Connect(zk));
        Assert.Contains("code -7", ex.Message);
        Assert.Contains("Comm Key", ex.Message);
        Assert.Contains("eTimeTrackLite", ex.Message);
        Assert.True(zk.Disposed);
    }

    [Fact]
    public async Task Missing_sdk_message_is_passed_through()
    {
        var zk = new FakeZk().On("connect", _ => throw new ZkCallException("The ZKTeco SDK (zkemkeeper) is not installed.", -9001));
        var ex = await Assert.ThrowsAsync<DeviceException>(() => Connect(zk));
        Assert.Equal("The ZKTeco SDK (zkemkeeper) is not installed.", ex.Message);
    }

    [Fact]
    public async Task Users_are_parsed_with_templates_and_face()
    {
        var zk = FakeZk.Standard().On("users", """
            [{"id":"1","name":"Ravi","password":"","privilege":3,"enabled":true,"card":"0012345678",
              "fingers":[{"finger":6,"flag":1,"data":"TSS1"},{"finger":5,"flag":3,"data":"TSS2"}],"face":"FACE","faceLength":4},
             {"id":"2","name":"Anu","password":"1234","privilege":9,"enabled":false,"card":""}]
            """);
        await using var d = await Connect(zk);
        var users = await d.GetUsersAsync(templates: true, faces: true);

        Assert.True(zk.Calls[^1].Args!["templates"]!.GetValue<bool>());
        Assert.Equal(2, users.Count);
        Assert.Equal(BioPrivilege.SuperAdmin, users[0].Privilege);
        Assert.True(users[0].IsAdmin);
        Assert.Equal(2, users[0].Fingers.Count);
        Assert.Equal(3, users[0].Fingers[1].Flag); // duress finger flag kept
        Assert.Equal("FACE", users[0].Face);
        Assert.Equal(BioPrivilege.SuperAdmin, users[1].Privilege); // out-of-range clamped
        Assert.False(users[1].Enabled);
    }

    [Fact]
    public async Task SetUsers_sends_templates_only_when_asked_and_maps_problems()
    {
        var zk = FakeZk.Standard().On("setUsers", """{"problems":[{"id":"1","what":"face","code":-103}]}""");
        await using var d = await Connect(zk);
        var user = new BioUser
        {
            Id = "1", Name = "Ravi", Privilege = BioPrivilege.Admin, Card = "123",
            Fingers = [new BioFinger(6, 1, "TSS1")], Face = "FACE", FaceLength = 4,
        };

        var problems = await d.SetUsersAsync([user], templates: false, faces: false);
        var sent = zk.Calls[^1].Args!["users"]![0]!.AsObject();
        Assert.Equal(2, sent["privilege"]!.GetValue<int>());
        Assert.Null(sent["fingers"]);
        Assert.Null(sent["face"]);

        problems = await d.SetUsersAsync([user], templates: true, faces: true);
        sent = zk.Calls[^1].Args!["users"]![0]!.AsObject();
        Assert.Equal("TSS1", sent["fingers"]![0]!["data"]!.GetValue<string>());
        Assert.Equal("FACE", sent["face"]!.GetValue<string>());
        var p = Assert.Single(problems);
        Assert.Contains("enrolled again", p.Reason);
    }

    [Fact]
    public async Task Logs_are_sorted_and_corrupt_rows_skipped()
    {
        var zk = FakeZk.Standard().On("logs", """
            [["5","2026-12-19T18:02:11",1,1,0],["5","2026-12-19T09:01:40",15,0,0],["7","0000-00-00T00:00:00",1,0,0]]
            """);
        await using var d = await Connect(zk);
        var logs = await d.GetLogsAsync();

        Assert.Equal(2, logs.Count);
        Assert.Equal(new DateTime(2026, 12, 19, 9, 1, 40), logs[0].Time);
        Assert.Equal("Face", logs[0].VerifyText);
        Assert.Equal("Check out", logs[1].InOutText);
    }

    [Fact]
    public async Task Sdk_errors_become_readable_messages()
    {
        var zk = FakeZk.Standard().On("clearAdmins", _ => throw new ZkCallException("The device refused to clear administrators.", -201));
        await using var d = await Connect(zk);
        var ex = await Assert.ThrowsAsync<DeviceException>(() => d.ClearAdministratorsAsync());
        Assert.Contains("busy", ex.Message);
    }

    [Fact]
    public void Copy_compatibility_follows_algorithm_versions()
    {
        BioDeviceInfo Info(string? fp, string? face, bool hasFace) =>
            new("M", null, null, null, null, null, null, fp, face, hasFace, new BioCounts(null, null, null, null, null, null, null, null, null, null));

        var same = ZkDevice.CopyCompatibility(Info("10", "7", true), Info("10", "7", true));
        Assert.True(same.Fingers);
        Assert.True(same.Faces);
        Assert.Null(same.Note);

        var fp = ZkDevice.CopyCompatibility(Info("9", null, false), Info("10", null, false));
        Assert.False(fp.Fingers);
        Assert.Contains("Fingerprint formats differ", fp.Note);

        var face = ZkDevice.CopyCompatibility(Info("10", "7", true), Info("10", "40", true));
        Assert.True(face.Fingers);
        Assert.False(face.Faces);
        Assert.Contains("faces must be enrolled again", face.Note);

        var noFaceTarget = ZkDevice.CopyCompatibility(Info("10", "7", true), Info("10", null, false));
        Assert.False(noFaceTarget.Faces);
        Assert.Null(noFaceTarget.Note);
    }

    [Theory]
    [InlineData("1", "Ravi", "", "", null)]
    [InlineData("", "Ravi", "", "", "required")]
    [InlineData("12a", "Ravi", "", "", "digits only")]
    [InlineData("1234567890", "Ravi", "", "", "digits only")]
    [InlineData("1", "Ravi", "12ab", "", "Password")]
    [InlineData("1", "Ravi", "", "12-34", "Card")]
    public void User_validation(string id, string name, string pwd, string card, string? error)
    {
        var result = ZkDevice.Validate(new BioUser { Id = id, Name = name, Password = pwd, Card = card });
        if (error is null) Assert.Null(result);
        else Assert.Contains(error, result);
    }
}

public class ZkSdkTests
{
    [Fact]
    public void Official_copy_check_needs_every_file_with_matching_hash()
    {
        var dir = Directory.CreateTempSubdirectory("netrix-zk").FullName;
        try
        {
            Assert.False(ZkSdk.IsOfficialCopy(dir));
            File.WriteAllText(Path.Combine(dir, "zkemkeeper.dll"), "not the real file");
            Assert.False(ZkSdk.IsOfficialCopy(dir));
            Assert.False(ZkSdk.IsOfficialCopy(Path.Combine(dir, "missing")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
        // On a PC where the SDK is installed, the installed copy must pass.
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Netrix", "ZKSDK", ZkSdk.OfficialVersion);
        if (File.Exists(Path.Combine(installed, "zkemkeeper.dll"))) Assert.True(ZkSdk.IsOfficialCopy(installed));
    }

    [Fact]
    public void Pe32_check_accepts_x86_and_rejects_others()
    {
        var dir = Directory.CreateTempSubdirectory("netrix-pe").FullName;
        try
        {
            static byte[] Pe(ushort machine)
            {
                var b = new byte[0x100];
                b[0] = (byte)'M'; b[1] = (byte)'Z';
                BitConverter.GetBytes(0x80).CopyTo(b, 0x3C);
                BitConverter.GetBytes(0x00004550u).CopyTo(b, 0x80);
                BitConverter.GetBytes(machine).CopyTo(b, 0x84);
                return b;
            }
            File.WriteAllBytes(Path.Combine(dir, "x86.dll"), Pe(0x014C));
            File.WriteAllBytes(Path.Combine(dir, "x64.dll"), Pe(0x8664));
            File.WriteAllText(Path.Combine(dir, "text.dll"), "not a dll");

            Assert.True(ZkSdk.IsPe32(Path.Combine(dir, "x86.dll")));
            Assert.False(ZkSdk.IsPe32(Path.Combine(dir, "x64.dll")));
            Assert.False(ZkSdk.IsPe32(Path.Combine(dir, "text.dll")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Sdk_folder_is_found_in_a_dealer_package_and_64_bit_copies_are_ignored()
    {
        var dir = Directory.CreateTempSubdirectory("netrix-sdk").FullName;
        try
        {
            var x64 = Directory.CreateDirectory(Path.Combine(dir, "SDK-Ver6.3.1", "64bit")).FullName;
            var x86 = Directory.CreateDirectory(Path.Combine(dir, "SDK-Ver6.3.1", "32bit")).FullName;
            var pe = new byte[0x100];
            pe[0] = (byte)'M'; pe[1] = (byte)'Z';
            BitConverter.GetBytes(0x80).CopyTo(pe, 0x3C);
            BitConverter.GetBytes(0x00004550u).CopyTo(pe, 0x80);
            BitConverter.GetBytes((ushort)0x8664).CopyTo(pe, 0x84);
            File.WriteAllBytes(Path.Combine(x64, "zkemkeeper.dll"), pe);
            BitConverter.GetBytes((ushort)0x014C).CopyTo(pe, 0x84);
            File.WriteAllBytes(Path.Combine(x86, "zkemkeeper.dll"), pe);

            Assert.Equal(x86, ZkSdk.FindSdkFolder(dir));
            Assert.Null(ZkSdk.FindSdkFolder(x64));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Official_manifest_covers_the_whole_sdk()
    {
        Assert.Equal(13, ZkSdk.OfficialFiles.Count);
        Assert.Contains("zkemkeeper.dll", ZkSdk.OfficialFiles.Keys);
        Assert.All(ZkSdk.OfficialFiles.Values, h => Assert.Matches("^[0-9a-f]{64}$", h));
    }

    /// <summary>Round trip through the real 32-bit helper (no device or SDK needed for this part).</summary>
    [Fact]
    public async Task Helper_process_round_trip()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Netrix.sln"))) root = Path.GetDirectoryName(root);
        var exe = new[] { "Debug", "Release" }
            .Select(c => Path.Combine(root ?? "", "artifacts", "zkhelper", c, "Netrix.ZkHelper.exe"))
            .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        Assert.NotNull(exe); // built with the solution

        using var helper = ZkHelperProcess.Start(exe);
        var ex = await Assert.ThrowsAsync<ZkCallException>(() => helper.CallAsync("info", null, TimeSpan.FromSeconds(20)));
        Assert.Equal("Not connected.", ex.Message);
        var unknown = await Assert.ThrowsAsync<ZkCallException>(() => helper.CallAsync("nope", null, TimeSpan.FromSeconds(20)));
        Assert.Contains("Unknown operation", unknown.Message);
    }
}
