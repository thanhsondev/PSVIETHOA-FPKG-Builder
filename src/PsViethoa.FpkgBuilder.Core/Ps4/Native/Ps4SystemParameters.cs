using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>
/// param.sfo của gói: các trường Publishing Tools tự ghi (PUBTOOLINFO, PUBTOOLVER, SYSTEM_VER…) và những gì phụ thuộc phiên bản hệ thống tối thiểu.
/// Các mốc phiên bản đo từ orbis-pub-cmd 3.87.
/// </summary>
internal sealed class Ps4SystemParameters
{
    public const uint ToolVersion = 0x03870000;
    public const uint DdsVersion = 0x01700000;
    public const uint PlayGoSdkVersion = 0x03000000;
    public const uint DevFlagVersion = 0x03500000;
    public const uint Attribute2Version = 0x04000000;
    public const uint Attribute2FlagVersion = 0x04500000;
    public const uint NewKeysVersion = 0x05000000;
    public const uint PatchVersion = 0x01700000;
    public const uint PatchGoVersion = 0x03000000;

    private readonly Ps4SfoDocument _document;

    /// <summary>Độ to của nhạc nền (snd0_loud=…) công cụ gốc đã đo và ghi trong PUBTOOLINFO của nguồn: giữ lại thay vì giải mã âm thanh để đo lại.</summary>
    private readonly string[] _soundLevels;

    public Ps4SystemParameters(byte[] sfo)
    {
        _document = Ps4SfoDocument.Parse(sfo);
        _soundLevels = this["PUBTOOLINFO"].Split(',').Where(v => v.StartsWith("snd0_loud=", StringComparison.Ordinal) || v.StartsWith("bgmhome_loud=", StringComparison.Ordinal)).ToArray();
    }

    public IEnumerable<string> Keys => _document.Entries.Select(e => e.Key);

    public string this[string key] => _document[key]?.Display ?? string.Empty;

    public uint Integer(string key) => _document[key] is { Format: Ps4SfoDocument.Integer, Data.Length: >= 4 } entry ? BinaryPrimitives.ReadUInt32LittleEndian(entry.Data) : 0;

    /// <summary>SYSTEM_VER của gói: mức cao nhất trong SDK của các tệp chạy và các tính năng gói dùng.</summary>
    public uint SystemVersion { get; private set; }

    /// <summary>Phiên bản SDK cao nhất (đã bỏ phần sửa lỗi), 0 khi không tệp nào ghi.</summary>
    public uint SdkVersion { get; private set; }

    /// <summary>Thêm / sửa các trường tự động của game và bản update. DLC không có SYSTEM_VER.</summary>
    /// <param name="attributeSdk">SDK quyết định bit tự động của ATTRIBUTE2: của game, với bản update là của base.</param>
    public void ApplyApplication(uint sdkVersion, uint attributeSdk, uint requiredVersion, uint? applicationType)
    {
        if (applicationType is { } type)
        {
            SetInteger("APP_TYPE", type);
        }

        SdkVersion = sdkVersion & 0xFFFFF000;
        SystemVersion = Math.Max(Math.Max(SdkVersion, requiredVersion), 0x01000000);
        for (var i = 1; i <= 7; i++)
        {
            Default("SERVICE_ID_ADDCONT_ADD_" + i, 20);
        }

        SetInteger("SYSTEM_VER", SystemVersion);
        if (SystemVersion >= DevFlagVersion && _document["DEV_FLAG"] == null)
        {
            SetInteger("DEV_FLAG", 0);
        }

        if (SystemVersion >= Attribute2Version)
        {
            // Hai bit này do công cụ đặt theo SDK, giá trị trong nguồn bị bỏ.
            SetInteger("ATTRIBUTE2", Integer("ATTRIBUTE2") & ~0x401u | (attributeSdk >= Attribute2FlagVersion ? 0x400u : 0));
        }

        if (SystemVersion >= NewKeysVersion)
        {
            SetInteger("PUBTOOLMINVER", 0x02990000);
        }
    }

    /// <summary>PUBTOOLINFO và PUBTOOLVER; các kích thước để 0 ở lượt đầu, độ dài trường không đổi nên bố trí gói không đổi.</summary>
    public void SetToolInfo(string created, string storageType, long packageSize, long bodySize, long cacheSize)
    {
        var text = new StringBuilder(created);
        if (SdkVersion != 0)
        {
            text.Append(CultureInfo.InvariantCulture, $",sdk_ver={SdkVersion:x8}");
        }

        if (storageType.Length > 0)
        {
            text.Append(",st_type=").Append(storageType);
        }

        foreach (var value in _soundLevels)
        {
            text.Append(',').Append(value);
        }

        if (packageSize > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $",img0_l0_size={(packageSize + 0xFFFFF) >> 20},img0_l1_size=0,img0_sc_ksize={bodySize >> 10},img0_pc_ksize={cacheSize >> 10}");
        }

        SetText("PUBTOOLINFO", text.ToString(), 0x200);
        SetInteger("PUBTOOLVER", ToolVersion);
    }

    /// <summary>sdk_ver ghi trong PUBTOOLINFO của một gói có sẵn, 0 nếu không có.</summary>
    public uint RecordedSdkVersion
    {
        get
        {
            var value = this["PUBTOOLINFO"].Split(',').FirstOrDefault(v => v.StartsWith("sdk_ver=", StringComparison.Ordinal));
            return value != null && uint.TryParse(value.AsSpan(8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var version) ? version : 0;
        }
    }

    public byte[] ToBytes() => _document.ToBytes();

    /// <summary>Digest các trường chính: mọi trường trừ tên, phiên bản, mã và trường tự ghi, theo thứ tự tên.</summary>
    public byte[] MajorDigest()
    {
        var text = new StringBuilder();
        foreach (var entry in _document.Entries.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (entry.Key is "TITLE_ID" or "VERSION" or "CONTENT_ID" or "PUBTOOLINFO" or "SYSTEM_VER" or "PARENTAL_LEVEL" || entry.Key.StartsWith("TITLE", StringComparison.Ordinal) ||
                entry.Key.StartsWith("SERVICE_ID_ADDCONT_ADD_", StringComparison.Ordinal))
            {
                continue;
            }

            text.Append(entry.Key);
            text.Append(entry.Format == Ps4SfoDocument.Integer ? "0x" + BinaryPrimitives.ReadUInt32LittleEndian(entry.Data).ToString("x8", CultureInfo.InvariantCulture) : entry.Display);
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
    }

    private void Default(string key, int maxLength)
    {
        if (_document[key] == null)
        {
            _document.Entries.Add(new Ps4SfoDocument.Entry { Key = key, Format = Ps4SfoDocument.Utf8, MaxLength = maxLength, Data = [0] });
        }
    }

    private void SetText(string key, string text, int maxLength)
    {
        _document.Remove(key);
        _document.Entries.Add(new Ps4SfoDocument.Entry { Key = key, Format = Ps4SfoDocument.Utf8, MaxLength = maxLength, Data = Encoding.UTF8.GetBytes(text + "\0") });
    }

    private void SetInteger(string key, uint value)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(data, value);
        _document.Remove(key);
        _document.Entries.Add(new Ps4SfoDocument.Entry { Key = key, Format = Ps4SfoDocument.Integer, MaxLength = 4, Data = data });
    }
}
