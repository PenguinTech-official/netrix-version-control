using System.Xml.Linq;
using Netrix.Core.Models;
using Netrix.Devices.Cameras;
using Netrix.Devices.Cameras.Dahua;
using Netrix.Devices.Cameras.Hikvision;
using Netrix.Devices.Cameras.Onvif;
using Xunit;

namespace Netrix.Tests;

public class HikvisionExtrasTests
{
    private const string Ns = "xmlns=\"http://www.hikvision.com/ver20/XMLSchema\" version=\"2.0\"";
    private static readonly string Ok = $"<ResponseStatus {Ns}><statusCode>1</statusCode><statusString>OK</statusString></ResponseStatus>";
    private static readonly DeviceEndpoint Ep = new("192.168.1.64", "admin", "Adm1n@pw");

    private static string Info(string type) =>
        $"<DeviceInfo {Ns}><model>M</model><deviceType>{type}</deviceType></DeviceInfo>";

    [Fact]
    public async Task Ptz_on_a_camera_and_through_an_nvr()
    {
        var cam = new FakeDevice().On("GET", "/ISAPI/System/deviceInfo", Info("IPDome")).On("PUT", "/ISAPI/PTZCtrl/channels/1/continuous", Ok);
        using (var d = new HikvisionDriver(Ep, cam))
        {
            await d.GetInfoAsync();
            await ((ICameraDriver)d).PtzMoveAsync(1, -0.5, 1.4, 0);
        }
        var body = XDocument.Parse(cam.Requests[^1].Body!);
        Assert.Equal("-50", body.Root!.Elements().First(e => e.Name.LocalName == "pan").Value);
        Assert.Equal("100", body.Root.Elements().First(e => e.Name.LocalName == "tilt").Value); // clamped

        var nvr = new FakeDevice().On("GET", "/ISAPI/System/deviceInfo", Info("NVR"))
            .On("PUT", "/ISAPI/ContentMgmt/PTZCtrlProxy/channels/3/continuous", Ok)
            .On("PUT", "/ISAPI/ContentMgmt/PTZCtrlProxy/channels/3/presets/2/goto", Ok);
        using var n = new HikvisionDriver(Ep, nvr);
        await n.GetInfoAsync();
        await ((ICameraDriver)n).PtzStopAsync(3);
        await ((ICameraDriver)n).PtzGotoPresetAsync(3, 2);
        Assert.Contains("<pan>0</pan>", nvr.Requests[1].Body);
        Assert.False(n.Features.HasFlag(CameraFeatures.Image)); // picture settings belong to the camera itself
    }

    [Fact]
    public async Task Image_settings_read_modify_write()
    {
        var color = $"<Color {Ns}><brightnessLevel>50</brightnessLevel><contrastLevel>45</contrastLevel><saturationLevel>55</saturationLevel><grayScale><grayScaleMode>indoor</grayScaleMode></grayScale></Color>";
        var dev = new FakeDevice().On("GET", "/ISAPI/System/deviceInfo", Info("IPCamera"))
            .On("GET", "/ISAPI/Image/channels/1/color", color)
            .On("GET", "/ISAPI/Image/channels/1/sharpness", $"<Sharpness {Ns}><SharpnessLevel>50</SharpnessLevel></Sharpness>")
            .On("PUT", "/ISAPI/Image/channels/1/color", Ok).On("PUT", "/ISAPI/Image/channels/1/sharpness", Ok);
        using var d = new HikvisionDriver(Ep, dev);
        await d.GetInfoAsync();
        ICameraDriver drv = d;
        Assert.Equal(new ImageSettings(1, 50, 45, 55, 50), await drv.GetImageAsync(1));

        await drv.SetImageAsync(new ImageSettings(1, 62, 45, 55, 70));
        var put = dev.Requests.First(r => r is { Method: "PUT", PathAndQuery: "/ISAPI/Image/channels/1/color" }).Body!;
        Assert.Contains("<brightnessLevel>62</brightnessLevel>", put);
        Assert.Contains("<grayScaleMode>indoor</grayScaleMode>", put); // untouched fields kept
        Assert.Contains("<SharpnessLevel>70</SharpnessLevel>", dev.Requests.Last(r => r.Method == "PUT").Body);
    }

    [Fact]
    public async Task Users_list_add_and_retry_without_login_password_on_old_firmware()
    {
        var list = $"<UserList {Ns}><User><id>1</id><userName>admin</userName><userLevel>Administrator</userLevel></User>" +
                   $"<User><id>2</id><userName>guard</userName><userLevel>Viewer</userLevel></User></UserList>";
        var bad = $"<ResponseStatus {Ns}><statusCode>6</statusCode><statusString>Invalid XML Content</statusString><subStatusCode>badXmlContent</subStatusCode></ResponseStatus>";
        var dev = new FakeDevice().On("GET", "/ISAPI/Security/users", list).On("POST", "/ISAPI/Security/users", bad);
        using var d = new HikvisionDriver(Ep, dev);
        ICameraDriver drv = d;

        var users = await drv.GetUsersAsync();
        Assert.Equal(CameraUserLevel.Administrator, users[0].Level);
        Assert.Equal(CameraUserLevel.User, users[1].Level);

        // Both attempts are refused here; what matters is the second one dropped loginPassword.
        await Assert.ThrowsAsync<DeviceException>(() => drv.AddUserAsync("installer", "Inst@1234", CameraUserLevel.Operator));
        var posts = dev.Requests.Where(r => r.Method == "POST").ToList();
        Assert.Equal(2, posts.Count);
        Assert.Contains("<id>3</id>", posts[0].Body);
        Assert.Contains("<loginPassword>Adm1n@pw</loginPassword>", posts[0].Body);
        Assert.DoesNotContain("loginPassword", posts[1].Body);

        await Assert.ThrowsAsync<NotSupportedException>(() => drv.AddUserAsync("boss", "Boss@1234", CameraUserLevel.Administrator));
        await Assert.ThrowsAsync<NotSupportedException>(() => drv.DeleteUserAsync(users[0]));
    }
}

public class DahuaExtrasTests
{
    private static readonly DeviceEndpoint Ep = new("192.168.1.108", "admin", "Adm1n@pw");

    [Theory]
    [InlineData(0, 1, 0, "Up", 8)]
    [InlineData(-0.5, 0, 0, "Left", 4)]
    [InlineData(1, -1, 0, "RightDown", 8)]
    [InlineData(0, 0, 0.5, "ZoomTele", 4)]
    [InlineData(0, 0, -1, "ZoomWide", 8)]
    [InlineData(0.05, 0, 0, "", 1)]
    public void Ptz_direction_codes(double pan, double tilt, double zoom, string code, int speed)
    {
        var (c, s) = DahuaDriver.PtzCode(pan, tilt, zoom);
        Assert.Equal(code, c);
        if (code.Length > 0) Assert.Equal(speed, s);
    }

    [Fact]
    public async Task Ptz_start_then_stop_uses_the_same_code()
    {
        var dev = new FakeDevice()
            .On("GET", "/cgi-bin/ptz.cgi?action=start&channel=2&code=LeftUp&arg1=8&arg2=8&arg3=0", "OK")
            .On("GET", "/cgi-bin/ptz.cgi?action=stop&channel=2&code=LeftUp&arg1=0&arg2=0&arg3=0", "OK");
        using var d = new DahuaDriver(Ep, dev);
        ICameraDriver drv = d;
        await drv.PtzMoveAsync(2, -1, 1, 0);
        await drv.PtzStopAsync(2);
        Assert.Equal(2, dev.Requests.Count);
    }

    [Fact]
    public void Image_reads_channel_and_sets_every_profile()
    {
        var color = DahuaText.Parse("""
            table.VideoColor[0][0].Brightness=50
            table.VideoColor[0][0].Contrast=50
            table.VideoColor[0][0].Saturation=50
            table.VideoColor[0][1].Brightness=40
            table.VideoColor[1][0].Brightness=55
            table.VideoColor[1][0].Contrast=48
            table.VideoColor[1][0].Saturation=60
            """);
        var sharp = DahuaText.Parse("table.VideoInSharpness[1][0].Sharpness=30");

        Assert.Equal(new ImageSettings(2, 55, 48, 60, 30), DahuaDriver.ReadImage(2, color, sharp));
        var q = DahuaDriver.BuildImageQuery(new ImageSettings(1, 70, null, null, 20), color, sharp);
        Assert.Equal("VideoColor[0][0].Brightness=70&VideoColor[0][1].Brightness=70", q); // no sharpness entry for channel 1
    }

    [Fact]
    public async Task Users_and_password_rules()
    {
        var dev = new FakeDevice().On("GET", "/cgi-bin/userManager.cgi?action=getUserInfoAll", """
            users[0].Group=admin
            users[0].Name=admin
            users[1].Group=user
            users[1].Name=guard
            """)
            .On("GET", "/cgi-bin/userManager.cgi?action=addUser&user.Name=installer&user.Password=Inst%401234&user.Group=user&user.Sharable=true&user.Reserved=false", "OK");
        using var d = new DahuaDriver(Ep, dev);
        ICameraDriver drv = d;
        var users = await drv.GetUsersAsync();
        Assert.Equal(["admin", "guard"], users.Select(u => u.Name));
        Assert.Equal(CameraUserLevel.Administrator, users[0].Level);

        await drv.AddUserAsync("installer", "Inst@1234", CameraUserLevel.User);
        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => drv.SetUserPasswordAsync(users[1], "New@12345"));
        Assert.Contains("Delete guard and add it again", ex.Message);
        await Assert.ThrowsAsync<NotSupportedException>(() => drv.DeleteUserAsync(users[0]));
    }
}

public class OnvifExtrasTests
{
    private static readonly DeviceEndpoint Ep = new("192.168.0.120", "camuser", "pw", HttpPort: 2020);

    private static FakeOnvif Camera() => new FakeOnvif()
        .On("GetSystemDateAndTime", """
            <tds:GetSystemDateAndTimeResponse><tds:SystemDateAndTime><tt:UTCDateTime><tt:Time><tt:Hour>8</tt:Hour><tt:Minute>0</tt:Minute><tt:Second>0</tt:Second></tt:Time>
            <tt:Date><tt:Year>2026</tt:Year><tt:Month>12</tt:Month><tt:Day>20</tt:Day></tt:Date></tt:UTCDateTime></tds:SystemDateAndTime></tds:GetSystemDateAndTimeResponse>
            """)
        .On("GetCapabilities", """
            <tds:GetCapabilitiesResponse><tds:Capabilities><tt:Media><tt:XAddr>http://192.168.0.120:2020/onvif/service</tt:XAddr></tt:Media>
            <tt:PTZ><tt:XAddr>http://192.168.0.120:2020/onvif/ptz</tt:XAddr></tt:PTZ><tt:Imaging><tt:XAddr>http://192.168.0.120:2020/onvif/img</tt:XAddr></tt:Imaging>
            </tds:Capabilities></tds:GetCapabilitiesResponse>
            """)
        .On("GetProfiles", """
            <trt:GetProfilesResponse><trt:Profiles token="p1"><tt:Name>main</tt:Name><tt:VideoSourceConfiguration token="vsc"><tt:SourceToken>vs1</tt:SourceToken></tt:VideoSourceConfiguration></trt:Profiles></trt:GetProfilesResponse>
            """)
        .On("ContinuousMove", "<tptz:ContinuousMoveResponse xmlns:tptz=\"http://www.onvif.org/ver20/ptz/wsdl\"/>")
        .On("GetPresets", """
            <tptz:GetPresetsResponse xmlns:tptz="http://www.onvif.org/ver20/ptz/wsdl"><tptz:Preset token="7"><tt:Name>Gate</tt:Name></tptz:Preset><tptz:Preset token="9"><tt:Name>Lift</tt:Name></tptz:Preset></tptz:GetPresetsResponse>
            """)
        .On("GotoPreset", "<tptz:GotoPresetResponse xmlns:tptz=\"http://www.onvif.org/ver20/ptz/wsdl\"/>")
        .On("GetImagingSettings", """
            <timg:GetImagingSettingsResponse xmlns:timg="http://www.onvif.org/ver20/imaging/wsdl"><timg:ImagingSettings>
            <tt:Brightness>128</tt:Brightness><tt:ColorSaturation>64</tt:ColorSaturation><tt:Contrast>255</tt:Contrast><tt:Sharpness>0</tt:Sharpness>
            </timg:ImagingSettings></timg:GetImagingSettingsResponse>
            """)
        .On("GetOptions", """
            <timg:GetOptionsResponse xmlns:timg="http://www.onvif.org/ver20/imaging/wsdl"><timg:ImagingOptions>
            <tt:Brightness><tt:Min>0</tt:Min><tt:Max>255</tt:Max></tt:Brightness><tt:ColorSaturation><tt:Min>0</tt:Min><tt:Max>255</tt:Max></tt:ColorSaturation>
            <tt:Contrast><tt:Min>0</tt:Min><tt:Max>255</tt:Max></tt:Contrast><tt:Sharpness><tt:Min>0</tt:Min><tt:Max>255</tt:Max></tt:Sharpness>
            </timg:ImagingOptions></timg:GetOptionsResponse>
            """)
        .On("SetImagingSettings", "<timg:SetImagingSettingsResponse xmlns:timg=\"http://www.onvif.org/ver20/imaging/wsdl\"/>")
        .On("GetUsers", "<tds:GetUsersResponse><tds:User><tt:Username>admin</tt:Username><tt:UserLevel>Administrator</tt:UserLevel></tds:User><tds:User><tt:Username>camuser</tt:Username><tt:UserLevel>Operator</tt:UserLevel></tds:User></tds:GetUsersResponse>")
        .On("CreateUsers", "<tds:CreateUsersResponse/>");

    [Fact]
    public async Task Ptz_continuous_move_and_preset_by_number()
    {
        var dev = Camera();
        using var d = new OnvifDriver(Ep, dev);
        ICameraDriver drv = d;
        await drv.PtzMoveAsync(1, 0.5, -0.25, 0);
        var move = XDocument.Parse(dev.Bodies.Last(b => b.Contains("ContinuousMove")));
        var panTilt = move.Descendants().First(e => e.Name.LocalName == "PanTilt");
        Assert.Equal("0.5", panTilt.Attribute("x")!.Value);
        Assert.Equal("-0.25", panTilt.Attribute("y")!.Value);
        Assert.Equal("p1", move.Descendants().First(e => e.Name.LocalName == "ProfileToken").Value);

        await drv.PtzGotoPresetAsync(1, 2); // no token "2": second preset
        Assert.Contains(">9<", dev.Bodies.Last(b => b.Contains("GotoPreset")));
        await drv.PtzGotoPresetAsync(1, 7); // token "7"
        Assert.Contains(">7<", dev.Bodies.Last(b => b.Contains("GotoPreset")));
        await Assert.ThrowsAsync<DeviceException>(() => drv.PtzGotoPresetAsync(1, 5));
    }

    [Fact]
    public async Task Imaging_is_scaled_to_percent_and_back()
    {
        var dev = Camera();
        using var d = new OnvifDriver(Ep, dev);
        ICameraDriver drv = d;
        Assert.Equal(new ImageSettings(1, 50, 100, 25, 0), await drv.GetImageAsync(1));

        await drv.SetImageAsync(new ImageSettings(1, 100, null, null, null));
        var set = XDocument.Parse(dev.Bodies.Last(b => b.Contains("SetImagingSettings")));
        var settings = set.Descendants().First(e => e.Name.LocalName == "ImagingSettings");
        Assert.Equal(["Brightness"], settings.Elements().Select(e => e.Name.LocalName));
        Assert.Equal("255", settings.Elements().First().Value);
    }

    [Fact]
    public async Task Users_list_create_and_refuse_deleting_own_account()
    {
        var dev = Camera();
        using var d = new OnvifDriver(Ep, dev);
        ICameraDriver drv = d;
        var users = await drv.GetUsersAsync();
        Assert.Equal(CameraUserLevel.Operator, users.Single(u => u.Name == "camuser").Level);
        await drv.AddUserAsync("viewer1", "View@1234", CameraUserLevel.User);
        Assert.Contains("<tt:UserLevel>User</tt:UserLevel>", dev.Bodies.Last(b => b.Contains("CreateUsers")));
        await Assert.ThrowsAsync<NotSupportedException>(() => drv.DeleteUserAsync(users.Single(u => u.Name == "camuser")));
    }
}

public class CameraUserRulesTests
{
    [Theory]
    [InlineData("installer", "Inst@1234", null)]
    [InlineData("", "Inst@1234", "required")]
    [InlineData("in staller", "Inst@1234", "letters")]
    [InlineData("installer", "short1A", "8-16")]
    [InlineData("installer", "abcdefgh", "Mix")]
    [InlineData("installer", "installer1", "must not contain")]
    public void Validates_name_and_password(string name, string password, string? error)
    {
        var r = CameraUserRules.Validate(name, password);
        if (error is null) Assert.Null(r);
        else Assert.Contains(error, r);
    }
}
