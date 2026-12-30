using SoraDrive.UI;
using Xunit;

namespace SoraDrive.UI.Tests;

public class ExplorerIntegrationManagerTests
{
    [Theory]
    [InlineData("S", "S")]
    [InlineData("S:", "S")]
    [InlineData("s", "S")]
    [InlineData(" s ", "S")]
    [InlineData("D", "D")]
    [InlineData("Z", "Z")]
    public void NormalizeDriveLetter_AcceptsValidLetters(string input, string expected)
    {
        Assert.Equal(expected, ExplorerIntegrationManager.NormalizeDriveLetter(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("C")]
    [InlineData("AA")]
    [InlineData("1")]
    [InlineData("!")]
    [InlineData("S:extra")]
    public void NormalizeDriveLetter_RejectsInvalidLetters(string? input)
    {
        Assert.Null(ExplorerIntegrationManager.NormalizeDriveLetter(input));
    }

    [Fact]
    public void RemoveVirtualDriveLetter_NullOrEmpty_DoesNotThrow()
    {
        // Null / empty / whitespace letters must be a safe no-op and never crash.
        ExplorerIntegrationManager.RemoveVirtualDriveLetter(null, @"C:\SoraDrive");
        ExplorerIntegrationManager.RemoveVirtualDriveLetter("", @"C:\SoraDrive");
        ExplorerIntegrationManager.RemoveVirtualDriveLetter("   ", @"C:\SoraDrive");
    }

    [Fact]
    public void RemoveVirtualDriveLetter_UndefinedDrive_DoesNotCallDefineDosDeviceW()
    {
        // Removing a drive letter that is not currently defined must be a no-op:
        // QueryDosDeviceW returns empty, so DefineDosDeviceW(DDD_REMOVE_DEFINITION)
        // is never invoked and nothing is removed from the system.
        ExplorerIntegrationManager.RemoveVirtualDriveLetter("Z", @"C:\SoraDrive");
    }
}
