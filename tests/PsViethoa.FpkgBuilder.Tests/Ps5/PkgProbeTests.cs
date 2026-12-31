using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using PsViethoa.FpkgBuilder.Core.Localization;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Ps5;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests.Ps5;

public sealed class PkgProbeTests
{
    [Theory]
    [InlineData(OuterImageMode.PlaintextNoAuth)]
    [InlineData(OuterImageMode.Native)]
    public void ReadsMetadataFromBuiltPackages(OuterImageMode mode)
    {
        MacCryptoGuard.Install();
        using var fixture = new PackageExtractionFixture();
        if (fixture.GetPackage(mode) is not { } path) return;
        var package = PkgProbe.Read(path);
        Assert.Equal(PackageExtractionFixture.ContentId, package.ContentId);
        Assert.Equal(PackageExtractionFixture.Title, package.Title);
        Assert.Equal(PackageRole.Base, package.Role);
        Assert.NotEmpty(package.Icon!);
    }

    [Theory]
    [InlineData("FIH", 0x20, 0, SavePlatform.Ps5, PackageRole.Base)]
    [InlineData("LIH", 0x26, 0, SavePlatform.Ps5, PackageRole.Base)]
    [InlineData("LIH", 0x20, 0x00100000, SavePlatform.Ps5, PackageRole.Patch)]
    [InlineData("FIH", 0x21, 0, SavePlatform.Ps5, PackageRole.Addon)]
    [InlineData("CNT", 0x1A, 0, SavePlatform.Ps4, PackageRole.Base)]
    [InlineData("CNT", 0x1A, 0x40000000, SavePlatform.Ps4, PackageRole.Patch)]
    [InlineData("CNT", 0x1B, 0, SavePlatform.Ps4, PackageRole.Addon)]
    [InlineData("CNT", 0x1C, 0, SavePlatform.Ps4, PackageRole.Addon)]
    [InlineData("CNT", 0x1E, 0, SavePlatform.Ps4, PackageRole.Patch)]
    public void HeaderDeterminesPlatformAndRole(string magic, uint type, uint flags, SavePlatform platform, PackageRole role)
    {
        using var file = new TestPackage(magic, type, flags);
        var before = File.ReadAllBytes(file.Path);
        var package = file.Read();
        Assert.Equal(platform, package.Platform);
        Assert.Equal(role, package.Role);
        Assert.Equal(platform == SavePlatform.Ps5 ? "PPSA12345" : "CUSA12345", package.TitleId);
        Assert.Equal("ABCDEFGHIJKLMNOP", package.Label);
        Assert.Equal(before.Length, package.Size);
        Assert.Equal(File.GetLastWriteTimeUtc(file.Path), package.ModifiedUtc);
        Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(file.Path)));
        if (magic == "FIH")
        {
            Assert.Equal(TestPackage.Title, package.DisplayName);
            Assert.Equal(TestPackage.Version, package.Version);
            Assert.Equal(TestPackage.Icon, package.Icon);
        }
    }

    [Theory]
    [InlineData("FIH", 0x58)]
    [InlineData("LIH", 0x30)]
    [InlineData("FIH", 0x18)]
    [InlineData("CNT", 0x430)]
    [InlineData("CNT", 0x418)]
    public void RejectsOutOfBoundsExtents(string magic, int offset)
    {
        using var file = new TestPackage(magic, magic == "CNT" ? 0x1Au : 0x20u);
        using (var output = File.OpenWrite(file.Path))
        {
            output.Position = offset;
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, ulong.MaxValue);
            output.Write(bytes);
        }
        var error = Assert.Throws<InvalidDataException>(file.Read);
        Assert.Equal(Loc.T("Install.Truncated"), error.Message);
    }

    [Fact]
    public void RejectsStandalonePs5MetadataBadMagicUnsafeIdAndShortFiles()
    {
        using var meta = new TestPackage("CNT");
        Assert.Equal(Loc.T("Install.MetadataOnly"), Assert.Throws<InvalidDataException>(meta.Read).Message);
        using var bad = new TestPackage("XYZ");
        Assert.Throws<InvalidDataException>(bad.Read);
        using var invalid = new TestPackage(id: TestPackage.Id.Replace('M', '/'));
        Assert.Throws<InvalidDataException>(invalid.Read);
        File.WriteAllBytes(meta.Path, "\u007fFIH"u8.ToArray());
        Assert.Throws<InvalidDataException>(meta.Read);
        Assert.Throws<OperationCanceledException>(() => PkgProbe.Read(meta.Path, new CancellationToken(true)));
    }

    [Fact]
    public void StableOrderByFirstGameRoleAndNumericPatchVersion()
    {
        using var file = new TestPackage();
        var game = file.Read();
        var other = game with { ContentId = game.ContentId.Replace("12345", "00001") };
        var first = game with { Role = PackageRole.Addon, Version = "2.0" };
        var second = first with { Version = "1.0" };
        var patch = game with { Role = PackageRole.Patch, Version = "1.10" };
        var previous = patch with { Version = "1.2" };
        var same = previous with { Path = "same.pkg" };
        var sorted = PkgProbe.Order([first, other, patch, previous, game, second, same]);
        Assert.Equal([game, previous, same, patch, first, second, other], sorted);
    }

    [Fact]
    public void EmbeddedHelperVersionMatchesClient()
    {
        var elf = HelperPayload.Elf();
        Assert.True(ElfLoader.IsElf(elf));
        var banner = Regex.Match(Encoding.ASCII.GetString(elf), @"PSVIETHOA-HELPER/([^+\x00;]+)\+([0-9a-fA-F]{8});");
        Assert.True(banner.Success);
        Assert.Equal(HelperPayload.Version, banner.Groups[1].Value);
        Assert.Equal(HelperPayload.Build, banner.Groups[2].Value, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void HelperRejectsInvalidStatusAndDecodesUtf8ControlFields()
    {
        Assert.Throws<IOException>(() => HelperReply.Parse("OKAY\n"));
        var title = "100% thử\t\nđược";
        Assert.Equal(title, HelperReply.Parse("OK\tname=" + HelperReply.Encode(title) + "\n").Text("name"));
        var ex = Assert.Throws<HelperException>(() => HelperReply.Parse("ERR\terror=sony\tcode=80431068\n"));
        Assert.True(ex.IsConsoleNetworkError);
    }
}
