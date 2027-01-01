using System.IO;
using InstantFind.Services;
using Xunit;

namespace InstantFind.Tests;

public class ReparseCrawlGateTests
{
    [Theory]
    [InlineData(@"C:\Users\arthub\OneDrive - Diebold Nixdorf", true)]
    [InlineData(@"C:\Users\arthub\OneDrive - Diebold Nixdorf\Docs", true)]
    [InlineData(@"C:\Users\arthub\OneDrive\file.txt", true)]
    [InlineData(@"C:/Users/x/OneDrive", true)]
    [InlineData(@"C:\Users\arthub\Documents", false)]
    [InlineData(@"C:\Users\arthub\Google Drive\Docs", false)]
    [InlineData(@"D:\data\junction-target", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsOneDriveNamedPath_detects_segments(string? path, bool expected)
    {
        Assert.Equal(expected, ReparseCrawlGate.IsOneDriveNamedPath(path));
    }

    [Theory]
    [InlineData(0x9000001Au, true)]   // IO_REPARSE_TAG_CLOUD
    [InlineData(0x9000101Au, true)]   // CLOUD_1
    [InlineData(0x9000F01Au, true)]   // CLOUD_F
    [InlineData(0xA0000003u, false)]  // MOUNT_POINT / junction
    [InlineData(0xA000000Cu, false)]  // SYMLINK
    [InlineData(0x80000020u, false)]  // CSV
    public void IsCloudFilesReparseTag_matches_cloud_family(uint tag, bool expected)
    {
        Assert.Equal(expected, ReparseCrawlGate.IsCloudFilesReparseTag(tag));
    }

    // tagOrNone < 0 means the tag was not read.
    [Theory]
    [InlineData(false, false, -1L, true)]                 // ordinary directory
    [InlineData(true, false, -1L, false)]                 // reparse, tag not read
    [InlineData(true, true, -1L, false)]                  // recall bit does not bypass a missing tag
    [InlineData(true, false, 0xA0000003L, false)]         // MOUNT_POINT / junction
    [InlineData(true, true, 0xA0000003L, false)]          // junction even with recall bit
    [InlineData(true, false, 0xA000000CL, false)]         // SYMLINK
    [InlineData(true, true, 0xA000000CL, false)]          // symlink even with recall bit
    [InlineData(true, false, 0x9000001AL, true)]          // IO_REPARSE_TAG_CLOUD
    [InlineData(true, true, 0x9000001AL, true)]           // CLOUD + recall
    [InlineData(true, false, 0x9000101AL, true)]          // CLOUD_1
    [InlineData(true, false, 0x9000F01AL, true)]          // CLOUD_F
    [InlineData(true, false, 0x80000020L, false)]         // CSV
    public void ShouldEnterReparseDirectory_decision_table(
        bool reparse, bool recall, long tagOrNone, bool expected)
    {
        var attrs = FileAttributes.Directory;
        if (reparse)
            attrs |= FileAttributes.ReparsePoint;
        if (recall)
            attrs |= (FileAttributes)0x00400000;
        uint? tag = tagOrNone < 0 ? null : (uint)tagOrNone;
        Assert.Equal(expected, ReparseCrawlGate.ShouldEnterReparseDirectory(attrs, tag));
    }

    [Fact]
    public void Junction_and_symlink_tags_match_win32_constants()
    {
        Assert.Equal(0xA0000003u, ReparseCrawlGate.IoReparseTagMountPoint);
        Assert.Equal(0xA000000Cu, ReparseCrawlGate.IoReparseTagSymlink);
        Assert.False(ReparseCrawlGate.ShouldEnterReparseDirectory(
            FileAttributes.Directory | FileAttributes.ReparsePoint,
            ReparseCrawlGate.IoReparseTagMountPoint));
        Assert.False(ReparseCrawlGate.ShouldEnterReparseDirectory(
            FileAttributes.Directory | FileAttributes.ReparsePoint,
            ReparseCrawlGate.IoReparseTagSymlink));
    }

    [Fact]
    public void OneDrive_name_does_not_bypass_reparse_tag()
    {
        // Path naming is not a shortcut. Without a Cloud Files tag the directory is skipped,
        // including when the folder is named OneDrive.
        var attrs = FileAttributes.Directory | FileAttributes.ReparsePoint;
        Assert.True(ReparseCrawlGate.IsOneDriveNamedPath(@"C:\Users\arthub\OneDrive - Diebold Nixdorf"));
        Assert.False(ReparseCrawlGate.ShouldEnterReparseDirectory(attrs, null));
        Assert.False(ReparseCrawlGate.ShouldEnterReparseDirectory(attrs, ReparseCrawlGate.IoReparseTagSymlink));
        Assert.False(ReparseCrawlGate.ShouldEnterReparseDirectory(attrs, ReparseCrawlGate.IoReparseTagMountPoint));
        Assert.True(ReparseCrawlGate.ShouldEnterReparseDirectory(attrs, 0x9000001Au));
        Assert.False(ReparseCrawlGate.ShouldEnterDirectoryReparsePoint(
            @"C:\Users\arthub\OneDrive - Diebold Nixdorf", attrs));
    }

    [Fact]
    public void ShouldSkip_plain_junction_reparse_dir()
    {
        var attrs = FileAttributes.Directory | FileAttributes.ReparsePoint;
        Assert.False(ReparseCrawlGate.ShouldEnterDirectoryReparsePoint(@"C:\Users\x\Documents\linked", attrs));
        Assert.False(ReparseCrawlGate.ShouldEnterReparseDirectory(attrs, ReparseCrawlGate.IoReparseTagMountPoint));
    }

    [Fact]
    public void ShouldEnter_non_reparse_directory()
    {
        var attrs = FileAttributes.Directory;
        Assert.True(ReparseCrawlGate.ShouldEnterDirectoryReparsePoint(@"C:\Users\x\Documents", attrs));
        Assert.True(ReparseCrawlGate.ShouldEnterReparseDirectory(attrs, null));
    }

    [Fact]
    public void File_reparse_point_is_not_entered()
    {
        var attrs = FileAttributes.ReparsePoint;
        Assert.False(ReparseCrawlGate.ShouldEnterReparseDirectory(attrs, 0x9000001Au));
    }
}
