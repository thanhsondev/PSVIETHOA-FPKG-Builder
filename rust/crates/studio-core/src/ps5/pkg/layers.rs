//! Những phần của gói nằm ngoài cây thư mục game: tệp của lớp PFS ngoài, mục CNT thô, gói bổ sung SI. Kèm bảng mô tả gói
//! và mẫu để đóng lại một DLC.

use std::{
    fs::{self, File},
    path::{Path, PathBuf},
};

use super::{Content, Package, container::entry_name};
use crate::{
    Error, Result,
    bytes::{be32_at, u32_at},
    error::IoContext as _,
    fsutil::{create_parent, dir_has_entries, require_space, safe_join, write_all_at},
    job::{JobCtx, Meter},
    package::bad,
    ps4::pkg::license_key,
    text::{format_size, group_digits},
};

/// Cỡ mỗi lượt chép.
const STEP: u64 = 8 << 20;

/// Một tệp của lớp PFS ngoài: tên, cỡ, các đoạn trong tệp gói.
#[derive(Debug, Clone)]
pub(super) struct OuterFile {
    pub path: String,
    pub size: u64,
    pub extents: Vec<(u64, u64)>,
}

/// Cỡ từng vùng của gói.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Areas {
    pub outer: u64,
    pub metadata: u64,
    /// 0: gói không có vùng SI, như mọi `app.pkg` lấy từ máy.
    pub supplement: u64,
}

fn internal_name(id: u32) -> String {
    let name = match id {
        0x1 => ".digests",
        0x10 => ".entry_keys",
        0x20 => ".image_key",
        0x80 => ".general_digests",
        0x100 => ".metas",
        0x200 => ".entry_names",
        _ => return entry_name(id).unwrap_or_else(|| format!("entry-{id:08x}.bin")),
    };
    name.to_owned()
}

/// Ghi tệp nhỏ, tạo thư mục cha khi thiếu.
fn put(out: &Path, name: &str, data: &[u8]) -> Result<()> {
    let to = safe_join(out, name)?;
    create_parent(&to)?;
    fs::write(&to, data).at(&to)
}

impl Package {
    #[must_use]
    pub fn areas(&self) -> Areas {
        let c = &self.container;
        Areas { outer: c.outer_size, metadata: c.cnt_size, supplement: c.len.saturating_sub(c.mounted_size()) }
    }

    /// Chép nguyên các tệp của lớp PFS ngoài (`pfs_image.dat`, `naps_pkg_layout.dat`…).
    ///
    /// # Errors
    /// Hết chỗ, lỗi đĩa, hoặc bị huỷ.
    pub fn export_outer(&self, out: &Path, ctx: JobCtx) -> Result<usize> {
        if self.outer.is_empty() {
            return Err(Error::invalid("Lớp ngoài của gói này không đọc được, nên không có gì để trích."));
        }
        fs::create_dir_all(out).at(out)?;
        let total = self.outer.iter().map(|f| f.size).sum();
        require_space(out, total)?;
        let meter = Meter::new(ctx, total);
        let mut buf = Vec::new();
        for file in &self.outer {
            let to = safe_join(out, &file.path)?;
            create_parent(&to)?;
            let target = File::create(&to).at(&to)?;
            let mut written = 0;
            for (start, len) in &file.extents {
                let mut at = 0;
                while at < *len {
                    ctx.cancel.check()?;
                    let now = STEP.min(len - at);
                    buf.resize(usize::try_from(now).unwrap_or(0), 0);
                    self.container.read_outer(&mut buf, start + at)?;
                    write_all_at(&target, &buf, written).at(&to)?;
                    at += now;
                    written += now;
                    meter.add(now, || file.path.clone());
                }
            }
        }
        meter.finish();
        Ok(self.outer.len())
    }

    /// Ghi mọi mục CNT, kể cả các bảng nội bộ.
    ///
    /// # Errors
    /// Passcode sai, gói hỏng, hoặc không ghi được.
    pub fn export_metadata(&self, out: &Path, ctx: JobCtx) -> Result<usize> {
        for entry in &self.container.entries {
            ctx.cancel.check()?;
            put(out, &internal_name(entry.id), &self.container.read(entry, &self.passcode)?)?;
        }
        Ok(self.container.entries.len())
    }

    /// Ghi các tệp của gói SI. 0 khi gói không có.
    ///
    /// # Errors
    /// Vùng SI hỏng, hoặc không ghi được.
    pub fn export_supplement(&self, out: &Path, ctx: JobCtx) -> Result<usize> {
        let Some(si) = self.container.supplement()? else { return Ok(0) };
        for name in si.names() {
            ctx.cancel.check()?;
            put(out, name, &si.read(name)?.unwrap_or_default())?;
        }
        Ok(si.len())
    }

    /// Mẫu để đóng lại gói DLC này: các tệp `sce_sys` và dự án `<Content ID>.gp5`. Không chép dữ liệu DLC.
    ///
    /// # Errors
    /// Không phải DLC, thư mục đã có nội dung, hoặc không ghi được.
    pub fn export_dlc_template(&self, out: &Path) -> Result<PathBuf> {
        if self.content() != Content::Dlc {
            return Err(Error::invalid("Chỉ xuất được mẫu từ gói DLC có dữ liệu."));
        }
        if out.is_dir() && dir_has_entries(out)? {
            return Err(Error::invalid(format!("Thư mục {} đã có nội dung: mẫu DLC cần một thư mục trống.", out.display())));
        }
        let mut key = None;
        let mut list = String::new();
        for entry in &self.container.entries {
            let Some(path) = entry.source_path() else { continue };
            let data = self.container.read(entry, &self.passcode)?;
            if path == "sce_sys/license.dat" {
                key = key.or_else(|| license_key(&data, self.content_id()));
            }
            if path == "sce_sys/license.info" {
                key = data.get(48..64).filter(|k| k.iter().any(|b| *b != 0)).map(crate::text::hex_lower).or(key);
            }
            put(out, &path, &data)?;
            // SDK tự tạo lại bản quyền và bảng băm mỗi lần đóng.
            if !crate::ps5::fpkg::is_generated(&path) {
                list.push_str(&format!("    <file dst_path=\"{path}\" src_path=\"{path}\"/>\n"));
            }
        }
        let project = out.join(format!("{}.gp5", self.content_id()));
        let text = format!(
            "<?xml version='1.0' encoding='utf-8'?>\n<psproject fmt=\"gp5\">\n  <volume>\n    <volume_type>prospero_ac</volume_type>\n    <package passcode=\"{}\" content_id=\"{}\" entitlement_key=\"{}\"/>\n  </volume>\n  <files>\n{list}  </files>\n  <rootdir src_path=\".\"/>\n</psproject>\n",
            self.passcode,
            self.content_id(),
            key.unwrap_or_else(|| "0".repeat(32)),
        );
        fs::write(&project, text).at(&project)?;
        Ok(project)
    }

    /// Các dòng mô tả gói: vùng, bảng nén, loại nội dung.
    ///
    /// # Errors
    /// Gói bị cụt.
    pub fn describe(&self) -> Result<Vec<(&'static str, String)>> {
        let c = &self.container;
        let areas = self.areas();
        let span = |at: u64, size: u64| format!("offset {} · {}", group_digits(at), format_size(size));
        let mut rows = vec![("Dung lượng", format!("{} ({} byte)", format_size(c.len), group_digits(c.len)))];
        let kind = match (c.fih.is_empty(), &self.blocked) {
            (true, _) => "Chỉ có metadata (CNT)",
            (false, Some(_)) => "FIH: chỉ xem được thông tin",
            (false, None) if c.cipher.is_some() => "FIH debug: Native, lớp ngoài mã hoá AES-XTS",
            (false, None) => "FIH debug: PLAINTEXT_NOAUTH, lớp ngoài không mã hoá",
        };
        rows.push(("Loại gói", kind.to_owned()));
        if let Some(signed) = c.fih.get(5) {
            rows.push(("FIH signed byte", format!("0x{signed:02X} ({})", if *signed == 0 { "debug" } else { "retail" })));
        }
        if areas.outer > 0 {
            rows.push(("PFS ngoài", span(c.outer, areas.outer)));
        }
        if let Some(image) = self.outer.iter().find(|f| f.path == "pfs_image.dat") {
            rows.push(("Ảnh trong (PPR-PFS)", format!("pfs_image.dat {} · mở ra {}", format_size(image.size), format_size(self.layout.size))));
            rows.push(("Bảng NAPS", format!("{} khối nén · {} tệp trong ảnh", group_digits(self.layout.spans.len() as u64), group_digits(self.layout.files.len() as u64))));
        }
        rows.push(("CNT", span(c.cnt, areas.metadata)));
        rows.push(("SI", if areas.supplement > 0 { span(c.mounted_size(), areas.supplement) } else { "không có".to_owned() }));
        let content = match self.content() {
            Content::Game => "Ứng dụng / trò chơi".to_owned(),
            Content::Dlc => "Nội dung bổ sung có dữ liệu (AC)".to_owned(),
            Content::Other(id) => format!("Loại 0x{id:X}"),
        };
        rows.push(("Loại nội dung", content));
        rows.push(("DRM", format!("0x{:X}", be32_at(&c.header, 0x70))));
        rows.push(("Cờ CNT", format!("0x{:08X}", be32_at(&c.header, 0x78))));
        rows.push(("Mục CNT", format!("{} ({} bảng nội bộ)", c.entries.len(), c.entries.iter().filter(|e| e.source_path().is_none()).count())));
        if self.blocked.is_none() {
            let wrong = c.bad_cross_digests()?;
            rows.push(("Mã băm chéo", if wrong.is_empty() { "khớp".to_owned() } else { format!("sai {}", wrong.join(", ")) }));
        }
        rows.push(("Tệp / thư mục", format!("{} / {}", group_digits(self.files.len() as u64), group_digits(self.dirs.len() as u64))));
        if !c.superblock.is_empty() {
            rows.push(("Khối PFS", format_size(u64::from(u32_at(&c.superblock, 0x20)))));
        }
        Ok(rows)
    }

    /// Lý do gói chỉ xem được thông tin; `None` khi đọc được trọn.
    #[must_use]
    pub fn blocked(&self) -> Option<&'static str> {
        self.blocked
    }

    /// Lớp ngoài mã hoá AES-XTS.
    #[must_use]
    pub fn encrypted(&self) -> bool {
        self.container.cipher.is_some()
    }

    pub(super) fn readable(&self) -> Result<()> {
        self.blocked.map_or(Ok(()), |why| Err(Error::invalid(why)))
    }

    pub(super) fn outer_file(&self, name: &str) -> Result<&OuterFile> {
        self.outer.iter().find(|f| f.path == name).ok_or_else(|| bad(format!("thiếu {name}")))
    }
}
