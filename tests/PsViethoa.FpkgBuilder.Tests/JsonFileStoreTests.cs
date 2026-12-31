using PsViethoa.FpkgBuilder.Core.Services;
using Xunit;

namespace PsViethoa.FpkgBuilder.Tests;

/// <summary>Tệp cấu hình: nhiều cửa sổ ứng dụng cùng lưu thì tệp luôn đọc được, và không để sót tệp tạm.</summary>
public sealed class JsonFileStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("psvh-json-");

    private sealed class Sample
    {
        public int Writer { get; set; }

        public string Text { get; set; } = "";
    }

    public void Dispose() => _root.Delete(true);

    [Fact]
    public void ManyWritersAtOnceLeaveOneReadableFile()
    {
        var path = Path.Combine(_root.FullName, "settings.json");
        Parallel.For(0, 64, writer => JsonFileStore.Save(path, new Sample { Writer = writer, Text = new string((char)('a' + writer % 26), 20_000) }));

        var last = JsonFileStore.Load<Sample>(path);
        Assert.Equal(20_000, last.Text.Length);
        Assert.Equal((char)('a' + last.Writer % 26), last.Text[0]);
        Assert.Equal(["settings.json"], _root.GetFiles().Select(file => file.Name));
    }

    [Fact]
    public void FailedSaveKeepsTheOldFile()
    {
        var path = Path.Combine(_root.FullName, "settings.json");
        Directory.CreateDirectory(path); // một thư mục chiếm tên: không thể thay
        Assert.False(JsonFileStore.Save(path, new Sample()));
        Assert.Empty(_root.GetFiles());
    }
}
