using PsViethoa.FpkgBuilder.Core.Models;
using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Giải nén luôn vào một thư mục trống: không trộn vào và không đè lên thứ đang có.</summary>
public sealed class FreeFolderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("psv-free-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string At(params string[] parts) => Path.Combine([_root, .. parts]);

    [Fact]
    public void Free_KeepsTheName_WhenTheFolderIsMissingOrEmpty()
    {
        Assert.Equal(At("Hades II PPSA36082"), GameFolderName.Free(At("Hades II PPSA36082")));
        Directory.CreateDirectory(At("Hades II PPSA36082"));
        Assert.Equal(At("Hades II PPSA36082"), GameFolderName.Free(At("Hades II PPSA36082")));
    }

    [Fact]
    public void Free_CountsUp_PastEveryFolderThatHoldsSomething()
    {
        foreach (var name in (string[])["Game", "Game (2)"])
        {
            Directory.CreateDirectory(At(name));
            File.WriteAllText(At(name, "eboot.bin"), "x");
        }

        Assert.Equal(At("Game (3)"), GameFolderName.Free(At("Game")));
        // Tệp trùng tên thư mục cũng là đã có.
        File.WriteAllText(At("Game (3)"), "x");
        Assert.Equal(At("Game (4)"), GameFolderName.Free(At("Game")));
        Assert.Equal("x", File.ReadAllText(At("Game", "eboot.bin")));
    }

    private static PackageEntry Entry(string path, PackageEntryKind kind = PackageEntryKind.File) => new(path, Path.GetFileName(path), kind, 1, 1, false, 0, 0, string.Empty);

    [Fact]
    public void AnyExists_SeesOnlyFilesThatWouldBeReplaced()
    {
        PackageEntry[] picked = [Entry("sce_sys", PackageEntryKind.Directory), Entry("sce_sys/param.json"), Entry("eboot.bin")];
        var folder = At("game");
        Assert.False(PackageReader.AnyExists(picked, folder));

        // Thư mục con đã có, hay tệp khác của cùng game đã trích trước đó: không trùng gì.
        Directory.CreateDirectory(Path.Combine(folder, "sce_sys"));
        File.WriteAllText(Path.Combine(folder, "sce_sys", "icon0.png"), "x");
        Assert.False(PackageReader.AnyExists(picked, folder));

        File.WriteAllText(Path.Combine(folder, "eboot.bin"), "x");
        Assert.True(PackageReader.AnyExists(picked, folder));
    }
}
