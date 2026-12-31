using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace PsViethoa.FpkgBuilder.Core.Services;

/// <summary>Đọc/ghi một object JSON ra tệp một cách an toàn (ghi tạm rồi đổi tên).</summary>
public static class JsonFileStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Thư mục dữ liệu ứng dụng theo hệ điều hành (Application Support / AppData).</summary>
    public static string AppDataDirectory(string appName)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create);
        if (string.IsNullOrEmpty(root))
        {
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }

        return Path.Combine(root, appName);
    }

    public static T Load<T>(string path) where T : class, new() => Load(path, static stream => JsonSerializer.Deserialize<T>(stream, Options));

    /// <summary>Như <see cref="Load{T}(string)"/> nhưng với mã đọc sinh sẵn lúc dựng: không phải dò kiểu lúc chạy (settings.json mất khoảng 30 ms mỗi lần mở ứng dụng).</summary>
    public static T Load<T>(string path, JsonTypeInfo<T> type) where T : class, new() => Load(path, stream => JsonSerializer.Deserialize(stream, type));

    private static T Load<T>(string path, Func<Stream, T?> read) where T : class, new()
    {
        try
        {
            if (File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                return read(stream) ?? new T();
            }
        }
        catch (Exception)
        {
            // Tệp hỏng không được phép chặn ứng dụng khởi động.
        }

        return new T();
    }

    public static bool Save<T>(string path, T value) where T : class => Save(path, stream => JsonSerializer.Serialize(stream, value, Options));

    public static bool Save<T>(string path, T value, JsonTypeInfo<T> type) where T : class => Save(path, stream => JsonSerializer.Serialize(stream, value, type));

    private static bool Save(string path, Action<Stream> write)
    {
        // Tên tạm riêng cho mỗi lượt ghi: hai cửa sổ ứng dụng cùng lưu thì không cắt ngang tệp tạm của nhau.
        var temporary = $"{path}.{Environment.ProcessId}-{Guid.NewGuid():N}.tmp";
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using (var stream = File.Create(temporary))
            {
                write(stream);
            }

            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception)
            {
            }

            return false;
        }
    }
}
