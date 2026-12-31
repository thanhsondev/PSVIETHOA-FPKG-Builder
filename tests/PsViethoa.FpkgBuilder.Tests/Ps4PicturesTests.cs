using ImageMagick;
using PsViethoa.FpkgBuilder.Core.Ps4;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Icon và ảnh nền PS4 sai kiểu trước đây làm dừng cả lượt đóng gói: gói phải dùng bản đã chuyển, và ảnh đúng kiểu thì không được đụng tới.</summary>
public sealed class Ps4PicturesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("psvh-anh-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string Draw(string name, uint width, uint height, MagickFormat format)
    {
        var path = Path.Combine(_root, name);
        using var image = new MagickImage(new MagickColor("#336699"), width, height);
        image.Write(path, format);
        return path;
    }

    private (SortedDictionary<string, string> Paths, List<string> Log) Repair(bool needsIcon, params (string Target, string Source)[] files)
    {
        var paths = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (target, source) in files)
        {
            paths[target] = source;
        }

        var log = new List<string>();
        var stage = Directory.CreateDirectory(Path.Combine(_root, "stage")).FullName;
        Ps4Pictures.Repair(paths, stage, needsIcon, (text, _) => log.Add(text));
        return (paths, log);
    }

    [Theory]
    [InlineData(512, 512, MagickFormat.Png32)]
    [InlineData(512, 512, MagickFormat.Png8)]
    [InlineData(512, 512, MagickFormat.Jpeg)]
    [InlineData(1024, 700, MagickFormat.Png24)]
    [InlineData(100, 100, MagickFormat.Png48)]
    public void WrongPictureIsConvertedAndTheSourceStaysAsItWas(int width, int height, MagickFormat format)
    {
        var icon = Draw("icon0.png", (uint)width, (uint)height, format);
        var before = File.ReadAllBytes(icon);
        var (paths, log) = Repair(true, ("sce_sys/icon0.png", icon), ("sce_sys/pic1.png", Draw("pic1.png", (uint)width, (uint)height, format)));
        Assert.Equal(2, log.Count);
        Assert.Equal(before, File.ReadAllBytes(icon));
        foreach (var (target, wanted) in new[] { ("sce_sys/icon0.png", (512u, 512u)), ("sce_sys/pic1.png", (1920u, 1080u)) })
        {
            Assert.StartsWith(Path.Combine(_root, "stage"), paths[target], StringComparison.Ordinal);
            var bytes = File.ReadAllBytes(paths[target]);
            Assert.Equal((8, 2), (bytes[24], bytes[25]));
            using var image = new MagickImage(bytes);
            Assert.Equal(wanted, (image.Width, image.Height));
            using var pixels = image.GetPixels();
            var color = pixels.GetPixel((int)image.Width / 2, (int)image.Height / 2).ToColor()!;
            Assert.InRange(color.R, 0x33 - 6, 0x33 + 6);
            Assert.InRange(color.B, 0x99 - 6, 0x99 + 6);
        }
    }

    [Fact]
    public void RightPicturesAndOtherFilesAreLeftAlone()
    {
        var icon = Draw("icon0.png", 512, 512, MagickFormat.Png24);
        var other = Draw("save_data.png", 228, 128, MagickFormat.Png32);
        var (paths, log) = Repair(true, ("sce_sys/icon0.png", icon), ("sce_sys/pic1.png", Draw("pic1.png", 1920, 1080, MagickFormat.Png24)), ("sce_sys/save_data.png", other), ("media/icon0.png", other));
        Assert.Empty(log);
        Assert.Equal((icon, other, other), (paths["sce_sys/icon0.png"], paths["sce_sys/save_data.png"], paths["media/icon0.png"]));
    }

    [Fact]
    public void BrokenPicturesDoNotStopThePackage()
    {
        var broken = Path.Combine(_root, "broken.png");
        File.WriteAllBytes(broken, File.ReadAllBytes(Draw("whole.png", 512, 512, MagickFormat.Png24))[..60]);
        var empty = Path.Combine(_root, "empty.png");
        File.WriteAllBytes(empty, []);
        var (paths, log) = Repair(true, ("sce_sys/icon0.png", broken), ("sce_sys/icon0_05.png", broken), ("sce_sys/pic1.png", empty));
        Assert.Equal(["sce_sys/icon0.png"], paths.Keys);
        Assert.Equal(3, log.Count);
        using var plain = new MagickImage(paths["sce_sys/icon0.png"]);
        Assert.Equal((512u, 512u), (plain.Width, plain.Height));

        // Update không bắt buộc có icon: PS4 lấy ảnh của game gốc, tốt hơn một ảnh trơn.
        Assert.Empty(Repair(false, ("sce_sys/icon0.png", broken)).Paths);
    }
}
