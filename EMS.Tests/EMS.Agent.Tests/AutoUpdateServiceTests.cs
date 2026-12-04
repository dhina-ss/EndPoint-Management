using System.Runtime.Versioning;
using System.Xml.Linq;
using EMS.Agent.Helpers;
using EMS.Agent.Services;

namespace EMS.Agent.Tests;

public class AutoUpdateServiceTests
{
    [Theory]
    [InlineData("1.0.28", "1.0.27", true)]
    [InlineData("1.1.0", "1.0.27", true)]
    [InlineData("2.0.0", "1.9.99", true)]
    [InlineData("v1.0.28", "1.0.27", true)]
    [InlineData("1.0.28", "v1.0.27", true)]
    [InlineData("1.0.27", "1.0.27", false)]
    [InlineData("1.0.26", "1.0.27", false)]
    [InlineData("0.9.9", "1.0.0", false)]
    [InlineData(null, "1.0.0", false)]
    [InlineData("", "1.0.0", false)]
    [InlineData("   ", "1.0.0", false)]
    public void IsNewerVersion_EvaluatesCorrectly(string? latest, string current, bool expected)
    {
        var result = AutoUpdateService.IsNewerVersion(latest, current);
        Assert.Equal(expected, result);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void BuildScheduledTaskXml_GeneratesValidSystemTaskWithoutCmd()
    {
        var xml = AutoUpdateLauncher.BuildScheduledTaskXml(
            @"C:\ProgramData\EMS.Agent\updates\TheLanceEMSSetup-1.0.36.exe",
            "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-");

        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("S-1-5-18", doc.Descendants(ns + "UserId").Single().Value);
        Assert.Equal("HighestAvailable", doc.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal(@"C:\ProgramData\EMS.Agent\updates\TheLanceEMSSetup-1.0.36.exe",
            doc.Descendants(ns + "Command").Single().Value);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
            doc.Descendants(ns + "Arguments").Single().Value);
        Assert.DoesNotContain("cmd.exe", xml, StringComparison.OrdinalIgnoreCase);
    }
}
