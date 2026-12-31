using System.Text.Json;
using PsViethoa.FpkgBuilder.Core.Fast;
using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Nửa khối 128 KiB chỉ có một giá trị byte: LibProsperoPkg đọc ra số 0, kể cả từ gói của Publishing Tools.</summary>
public sealed class NapsConstantBlocksTests
{
    /// <summary>Các byte này đo từ gói do Publishing Tools 2.79 tạo.</summary>
    [Theory]
    [InlineData("27FFFC0003005E00", 131_072, 0x78)]
    [InlineData("24617C0003005E00", 71_776, 0x78)]
    [InlineData("27FFFC0003004000", 131_072, 0x00)]
    public void Constant_IsReadFromThePackedForm(string packed, int length, int value)
    {
        Assert.True(NapsConstantBlocks.TryReadConstant(Convert.FromHexString(packed), length, out var actual));
        Assert.Equal(value, actual);
        Assert.False(NapsConstantBlocks.TryReadConstant(Convert.FromHexString(packed), length - 1, out _));
    }

    [Fact]
    public async Task Extract_KeepsBlocksOfOneValue()
    {
        if (!BuildEngine.KeysAvailable || !FastNative.IsAvailable)
        {
            return;
        }

        const string ContentId = "EP9999-PPSA99997_00-PSVIETHOACONST00";
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "psviethoa-const-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var source = Path.Combine(root, "game");
            Directory.CreateDirectory(Path.Combine(source, "sce_sys"));
            File.WriteAllText(Path.Combine(source, "sce_sys", "param.json"), JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["contentId"] = ContentId,
                ["contentVersion"] = "01.000.000",
                ["masterVersion"] = "01.00",
                ["titleId"] = "PPSA99997",
                ["sdkVersion"] = "0x0450000000000000",
                ["requiredSystemSoftwareVersion"] = "0x0450000000000000",
                ["applicationCategoryType"] = 0,
                ["applicationDrmType"] = "standard",
                ["localizedParameters"] = new Dictionary<string, object> { ["defaultLanguage"] = "en-US", ["en-US"] = new Dictionary<string, string> { ["titleName"] = "Constant" } },
            }));
            File.WriteAllBytes(Path.Combine(source, "sce_sys", "keystone"), new byte[96]);
            var module = new byte[65536];
            new byte[] { 0x54, 0x14, 0xF5, 0xEE }.CopyTo(module, 0);
            File.WriteAllBytes(Path.Combine(source, "eboot.bin"), module);
            var random = new Random(4);
            var noise = new byte[131_072];
            random.NextBytes(noise);
            var files = new Dictionary<string, byte[]>
            {
                ["one-value.bin"] = Repeat(0x78, 600_000),
                ["short.bin"] = Repeat(0xFF, 5_000),
                ["nine.bin"] = Repeat(0x01, 9),
                ["eight.bin"] = Repeat(0x02, 8),
                ["zeros.bin"] = new byte[300_000],
                ["second-half.bin"] = [.. noise, .. Repeat(0xAB, 131_072)],
                ["first-half.bin"] = [.. Repeat(0xCD, 131_072), .. noise],
                ["runs.bin"] = Enumerable.Range(0, 200).SelectMany(i => Repeat((byte)i, 1 + random.Next(3000))).ToArray(),
            };
            foreach (var (name, data) in files)
            {
                File.WriteAllBytes(Path.Combine(source, name), data);
            }

            var outcome = await new BuildEngine().BuildAsync(
                new BuildRequest
                {
                    NativeEngine = NativeEngineMode.Required,
                    SourcePath = source,
                    OutputFolder = Path.Combine(root, "out"),
                    TemporaryFolder = Path.Combine(root, "tmp"),
                    ContentId = ContentId,
                    Title = "Constant",
                    SdkCompressionLevel = 4,
                    PreventSleep = false,
                },
                _ => { },
                null,
                CancellationToken.None);
            using var reader = PackageReader.Open(outcome.OutputPath, new string('0', 32), null, CancellationToken.None);
            foreach (var (name, data) in files)
            {
                var entry = reader.Entries.Single(item => item.Path == name);
                Assert.True(data.AsSpan().SequenceEqual(reader.ReadAllBytes(entry)), name);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }

        static byte[] Repeat(byte value, int count)
        {
            var data = new byte[count];
            data.AsSpan().Fill(value);
            return data;
        }
    }
}
