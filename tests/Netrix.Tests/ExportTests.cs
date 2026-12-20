using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Netrix.Core.Export;
using Netrix.Data.Vault;
using Xunit;

namespace Netrix.Tests;

public class XlsxWriterTests
{
    private static Dictionary<string, string> Parts(byte[] xlsx)
    {
        using var zip = new ZipArchive(new MemoryStream(xlsx));
        return zip.Entries.ToDictionary(e => e.FullName, e => new StreamReader(e.Open()).ReadToEnd());
    }

    [Fact]
    public void Writes_a_valid_package_with_typed_cells()
    {
        using var ms = new MemoryStream();
        XlsxWriter.Write(ms, new XlsxSheet("Attendance: Dec/2026", ["User ID", "Name", "Time", "Count"],
        [
            ["7", "Ravi & <Co>", new DateTime(2026, 12, 19, 9, 1, 40), 3],
            ["8", "=HYPERLINK(\"http://x\")", new DateTime(2026, 12, 19), null],
        ]));
        var parts = Parts(ms.ToArray());

        Assert.Contains("[Content_Types].xml", parts.Keys);
        Assert.Contains("xl/worksheets/sheet1.xml", parts.Keys);
        Assert.Contains("name=\"Attendance Dec2026\"", parts["xl/workbook.xml"]); // illegal sheet-name chars removed
        var sheet = parts["xl/worksheets/sheet1.xml"];
        Assert.Contains("Ravi &amp; &lt;Co&gt;", sheet);
        Assert.Contains("<c r=\"D2\"><v>3</v></c>", sheet);                       // number, not text
        Assert.Contains("s=\"2\"><v>46375.37615", sheet);                          // date-time as Excel serial
        Assert.Contains("<c r=\"C3\" s=\"3\">", sheet);                            // date only
        Assert.DoesNotContain("<f>", sheet);                                       // formulas never written
        Assert.Contains("t=\"inlineStr\"><is><t xml:space=\"preserve\">=HYPERLINK", sheet);
        Assert.Contains("<autoFilter ref=\"A1:D3\"/>", sheet);
    }

    [Theory]
    [InlineData(0, "A")]
    [InlineData(25, "Z")]
    [InlineData(26, "AA")]
    [InlineData(701, "ZZ")]
    [InlineData(702, "AAA")]
    public void Column_letters(int index, string expected) => Assert.Equal(expected, XlsxWriter.Col(index));

    [Fact]
    public void Control_characters_from_devices_are_dropped()
    {
        using var ms = new MemoryStream();
        XlsxWriter.Write(ms, new XlsxSheet("S", ["Name"], [["Ra\u0001vi\u0000"]]));
        Assert.Contains(">Ravi<", Parts(ms.ToArray())["xl/worksheets/sheet1.xml"]);
    }
}

public class EncryptedFileTests
{
    private static readonly VaultCrypto.KdfParameters Fast = new(8 * 1024, 1, 1);

    [Fact]
    public void Round_trip_and_wrong_password()
    {
        var data = Encoding.UTF8.GetBytes("{\"users\":[1,2,3]}");
        var file = EncryptedFile.Protect("NETRIXBIO", "correct horse", data, Fast);

        Assert.StartsWith("NETRIXBIO", Encoding.ASCII.GetString(file, 0, 9));
        Assert.DoesNotContain("users", Encoding.UTF8.GetString(file));
        Assert.Equal(data, EncryptedFile.Unprotect("NETRIXBIO", "correct horse", file));
        Assert.ThrowsAny<CryptographicException>(() => EncryptedFile.Unprotect("NETRIXBIO", "wrong password", file));
    }

    [Fact]
    public void Header_tampering_and_wrong_kind_are_rejected()
    {
        var file = EncryptedFile.Protect("NETRIXBIO", "correct horse", [1, 2, 3], Fast);
        Assert.Throws<InvalidDataException>(() => EncryptedFile.Unprotect("NETRIXVLT", "correct horse", file));

        var tampered = (byte[])file.Clone();
        tampered[^1] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => EncryptedFile.Unprotect("NETRIXBIO", "correct horse", tampered));

        var weakened = (byte[])file.Clone();
        BitConverter.GetBytes(16 * 1024).CopyTo(weakened, 10); // header is authenticated: changing KDF memory breaks it
        Assert.ThrowsAny<CryptographicException>(() => EncryptedFile.Unprotect("NETRIXBIO", "correct horse", weakened));
    }

    [Fact]
    public void Short_passwords_are_refused() =>
        Assert.Throws<ArgumentException>(() => EncryptedFile.Protect("NETRIXBIO", "short", [1], Fast));
}
