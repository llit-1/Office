using Microsoft.AspNetCore.Http;
using Office.Server.ExcelAddin;
using Xunit;

namespace Office.Server.Tests;

public class ExcelAddinHostingTests
{
    private const string Portal = "'self' https://localhost:5173";

    [Theory]
    [InlineData("/excel")]
    [InlineData("/excel/taskpane.html")]
    [InlineData("/excel/assets/taskpane-abc.js")]
    public void AddinFolder_AllowsOfficeFrames(string path)
    {
        var value = ExcelAddinHosting.FrameAncestors(new PathString(path), Portal);

        Assert.StartsWith(Portal + " ", value);
        Assert.Contains("https://*.officeapps.live.com", value);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/api/assistant/chats")]
    [InlineData("/excelreports")]
    [InlineData("/reports/excel")]
    public void RestOfPortal_KeepsPortalFramesOnly(string path)
    {
        Assert.Equal(Portal, ExcelAddinHosting.FrameAncestors(new PathString(path), Portal));
    }

    [Fact]
    public void ContentTypes_ServeInstallerAndKeepStandardTypes()
    {
        var provider = ExcelAddinHosting.ContentTypes();

        Assert.True(provider.TryGetContentType("install.cmd", out var cmd));
        Assert.Equal("application/octet-stream", cmd);
        Assert.True(provider.TryGetContentType("manifest.xml", out var xml));
        Assert.Contains("xml", xml);
        Assert.True(provider.TryGetContentType("taskpane.js", out _));
    }
}
