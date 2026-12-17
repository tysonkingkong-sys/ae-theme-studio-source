using System;
using System.IO;
using System.Text;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

public class PrefsFileTests
{
    const string Sample =
        "# Text File Version 1.1\r\n" +
        "# After Effects Preferences\r\n" +
        "\r\n" +
        "[\"Label Preference Color Section 5\"]\r\n" +
        "\t\"Label Color ID 2 # 1\" = FFB5\"88\"\r\n" +
        "\t\"Label Color ID 2 # 2\" = FFE4D8\"L\"\r\n" +
        "\r\n" +
        "[\"Long\"]\r\n" +
        "\t\"List\" = \"Custom\"1F\"After Effects Classic Lig\"\\\r\n" +
        "\t\t\"ht\"1F\"Neon\"\r\n" +
        "\t\"Zed\" = \"1\"\r\n" +
        "\r\n";

    [Theory]
    [InlineData("FFB5\"88\"", new byte[] { 0xFF, 0xB5, 0x38, 0x38 })]
    [InlineData("FF\"g}\"E0", new byte[] { 0xFF, 0x67, 0x7D, 0xE0 })]
    [InlineData("\"0.079000\"", new byte[] { 0x30, 0x2E, 0x30, 0x37, 0x39, 0x30, 0x30, 0x30 })]
    [InlineData("01", new byte[] { 0x01 })]
    public void DecodesAeValues(string raw, byte[] expected) => Assert.Equal(expected, AePrefsFile.DecodeBytes(raw));

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xB5, 0x38, 0x38 }, "FFB5\"88\"")]
    [InlineData(new byte[] { 0xFF, 0x67, 0x7D, 0xE0 }, "FF\"g}\"E0")]
    [InlineData(new byte[] { 0xFF, 0x22, 0x5C, 0x41 }, "FF225C\"A\"")]
    public void EncodesLikeAe(byte[] bytes, string expected)
    {
        Assert.Equal(expected, AePrefsFile.EncodeBytes(bytes));
        Assert.Equal(bytes, AePrefsFile.DecodeBytes(expected));
    }

    [Fact]
    public void UntouchedFileRoundTripsExactly() => Assert.Equal(Sample, AePrefsFile.Parse(Sample).ToText());

    [Fact]
    public void ReadsContinuationLines()
    {
        var prefs = AePrefsFile.Parse(Sample);
        Assert.Equal("Custom\u001FAfter Effects Classic Light\u001FNeon", prefs.GetString("Long", "List"));
        Assert.Equal("1", prefs.GetString("Long", "Zed"));
    }

    [Fact]
    public void ReplacingMultiLineValueRemovesContinuation()
    {
        var prefs = AePrefsFile.Parse(Sample);
        prefs.SetString("Long", "List", "X");
        Assert.Equal("X", prefs.GetString("Long", "List"));
        Assert.Equal("1", prefs.GetString("Long", "Zed"));
        Assert.DoesNotContain("\"ht\"", prefs.ToText());
    }

    [Fact]
    public void ChangesOnlyTheTargetLine()
    {
        var prefs = AePrefsFile.Parse(Sample);
        prefs.SetBytes("Label Preference Color Section 5", "Label Color ID 2 # 1", new byte[] { 0xFF, 0x12, 0x34, 0x56 });
        Assert.Equal(Sample.Replace("FFB5\"88\"", "FF12\"4V\""), prefs.ToText());
    }

    [Fact]
    public void InsertsMissingKeyInOrdinalOrder()
    {
        var prefs = AePrefsFile.Parse(Sample);
        prefs.SetString("Long", "Middle", "m");
        var text = prefs.ToText();
        Assert.True(text.IndexOf("\"List\"") < text.IndexOf("\"Middle\"") && text.IndexOf("\"Middle\"") < text.IndexOf("\"Zed\""));
        Assert.Equal("m", prefs.GetString("Long", "Middle"));
    }

    [Fact]
    public void AddsMissingSection()
    {
        var prefs = AePrefsFile.Parse(Sample);
        prefs.SetString("New Section", "Key", "v");
        Assert.Equal("v", prefs.GetString("New Section", "Key"));
        Assert.StartsWith(Sample, prefs.ToText());
    }

    [Fact]
    public void Utf8LabelNamesRoundTrip()
    {
        var prefs = AePrefsFile.Parse(Sample);
        prefs.SetString("Long", "Name", "Sakura 桜");
        Assert.Equal("Sakura 桜", prefs.GetString("Long", "Name"));
    }

    [Theory]
    [InlineData("\t\"Pref_SCRIPTING_FILE_NETWORK_SECURITY\" = \"1\"\n", true)]
    [InlineData("\t\"Pref_SCRIPTING_FILE_NETWORK_SECURITY\" = \"0\"\n", false)]
    [InlineData("\t\"Something else\" = \"1\"\n", false)] // never set: After Effects starts with it off
    [InlineData(null, true)]                                    // no settings file to read: don't blame the setting
    public void ScriptsMayWriteFollowsAfterEffectsOwnSetting(string? entry, bool expected)
    {
        var dir = Path.Combine(Path.GetTempPath(), "aets-scripts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ae = new AeInstallation("26.5", dir);
            if (entry != null) File.WriteAllText(ae.MainPrefs, "# Adobe After Effects 26.5 Prefs File\n\n[\"Main Pref Section v2\"]\n" + entry, Encoding.Latin1);
            Assert.Equal(expected, ae.ScriptsMayWrite);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
