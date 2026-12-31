using System.IO.MemoryMappedFiles;
using LibOrbisPkg.PKG;
using PsViethoa.FpkgBuilder.Core.Localization;

namespace PsViethoa.FpkgBuilder.Core.Ps4.Native;

/// <summary>Những gì bản update lấy từ gói base: digest, PlayGo, bảng discmap và phiên bản hệ thống. Gói base chỉ được đọc.</summary>
internal sealed record Ps4BaseReference(byte[] ContentDigest, byte[] GameDigest, byte[] PlayGoChunkDat, byte[] DiscMap, uint SystemVersion, uint SdkVersion)
{
    public static Ps4BaseReference Read(string path, string passcode)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var pkg = Ps4PackageReader.Read(source);
        if (!pkg.CheckPasscode(passcode))
        {
            throw new InvalidDataException(Loc.T("Ps4.Job.BaseUnreadable"));
        }

        var playGo = Ps4PackageReader.ReadMeta(path, "playgo-chunk.dat", passcode) ?? throw new InvalidDataException(Loc.F("Ps4.Native.BaseLacks", "playgo-chunk.dat"));
        var sfo = Ps4PackageReader.ReadMeta(path, "param.sfo", passcode) ?? throw new InvalidDataException(Loc.F("Ps4.Native.BaseLacks", "param.sfo"));
        using var mapping = MemoryMappedFile.CreateFromFile(source, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
        using var accessor = mapping.CreateViewAccessor((long)pkg.Header.pfs_image_offset, (long)pkg.Header.pfs_image_size, MemoryMappedFileAccess.Read);
        var pfs = Ps4PackageReader.OpenPfs(pkg, accessor, passcode, _ => { });
        var file = pfs.GetAllFiles().FirstOrDefault(f => f.FullName.TrimStart('/') is "uroot/" + Ps4DiscMap.BaseName or Ps4DiscMap.BaseName)
            ?? throw new InvalidDataException(Loc.F("Ps4.Native.BaseLacks", Ps4DiscMap.BaseName));
        var map = new byte[checked((int)file.size)];
        using (var view = file.GetView())
        {
            view.Read(0, map, 0, map.Length);
        }

        var parameters = new Ps4SystemParameters(sfo);
        return new Ps4BaseReference(pkg.GeneralDigests.Digests[GeneralDigest.ContentDigest], pkg.GeneralDigests.Digests[GeneralDigest.GameDigest], playGo, map,
            parameters.Integer("SYSTEM_VER"), parameters.RecordedSdkVersion);
    }
}
