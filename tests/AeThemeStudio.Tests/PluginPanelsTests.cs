using System.IO;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

public sealed class PluginPanelsTests
{
    [Fact]
    public void OnlyAfterEffectsPortsAreReadFromThePanelsDebugFiles()
    {
        var folder = Directory.CreateTempSubdirectory("panels").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "one"));
            File.WriteAllText(Path.Combine(folder, "one", ".debug"),
                "<ExtensionList><Extension Id=\"a\"><HostList><Host Name=\"PPRO\" Port=\"8000\"/><Host Name=\"AEFT\" Port=\"7000\"/></HostList></Extension>" +
                "<Extension Id=\"b\"><HostList><Host Name=\"AEFT\" Port=\"7001\" /></HostList></Extension></ExtensionList>");
            Directory.CreateDirectory(Path.Combine(folder, "two"));
            File.WriteAllText(Path.Combine(folder, "two", ".debug"), "<Host Name=\"AEFT\" Port=\"7000\"/>"); // the same port again
            Directory.CreateDirectory(Path.Combine(folder, "no-debug-file"));

            Assert.Equal(new[] { 7000, 7001 }, PluginPanels.Ports(new[] { folder, Path.Combine(folder, "missing") }));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
