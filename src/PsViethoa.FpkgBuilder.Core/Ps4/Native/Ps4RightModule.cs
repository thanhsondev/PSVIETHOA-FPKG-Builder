namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// sce_sys/about/right.sprx: mô-đun Publishing Tools đưa vào mọi base và update. Nhúng sẵn trong Core nên đóng gói không cần orbis-pub-cmd.exe; tệp gốc là
/// một đoạn nguyên vẹn của chương trình đó (nguồn gốc và SHA-256: libs/orbis-pub/README.md).
/// </summary>
internal static class Ps4RightModule
{
    public const int Size = 15860;
    public const string Hash = "3b87ffcc0cfe3e4536ba0ea9a88a5e66bde27f23c9982bea5a6f2fcc299b902e";

    /// <summary>Vị trí của mô-đun trong orbis-pub-cmd.exe 3.87.</summary>
    public const int OffsetInTool = 2_741_160;

    private const string ResourceName = "PsViethoa.FpkgBuilder.Core.Ps4Right.sprx";

    public static byte[] Load()
    {
        using var stream = typeof(Ps4RightModule).Assembly.GetManifestResourceStream(ResourceName) ?? throw new InvalidOperationException(ResourceName);
        var data = new byte[Size];
        stream.ReadExactly(data);
        return data;
    }
}
