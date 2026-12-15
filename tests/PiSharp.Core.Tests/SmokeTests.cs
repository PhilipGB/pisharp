using PiSharp.Core;
using Xunit;

namespace PiSharp.Core.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void VersionIsPinned() => Assert.Equal("1.10.0", VersionInfo.PiVersion);
}
