//! Giải thư mục game trong ảnh ra ổ. Mượn bộ xả của gói: coi mọi tệp nằm nối nhau trong một dải địa chỉ.

use std::{
    fs::{self, OpenOptions},
    path::Path,
};

use super::{Data, Entry, Image};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{dir_has_entries, full_path},
    job::JobCtx,
    package::{
        ReadAt,
        unpack::{self, Contents, PackageFile, Place},
    },
    pipeline,
    text::format_size,
};

/// Đọc nhiều hơn thế này thì ổ cơ chỉ chạy qua chạy lại.
const PLAIN_READERS: usize = 4;

/// Tệp thứ `i` chiếm dải `starts[i]..starts[i + 1]`.
struct Files<'a> {
    image: &'a Image,
    entries: Vec<&'a Entry>,
    starts: Vec<u64>,
}

impl Files<'_> {
    fn locate(&self, at: u64) -> (&Entry, u64) {
        let i = self.starts.partition_point(|s| *s <= at).clamp(1, self.entries.len());
        (self.entries[i - 1], at - self.starts[i - 1])
    }
}

struct Reader<'a>(&'a Files<'a>);

impl ReadAt for Reader<'_> {
    fn read_at(&mut self, at: u64, out: &mut [u8]) -> Result<()> {
        if out.is_empty() {
            return Ok(());
        }
        let (entry, skip) = self.0.locate(at);
        self.0.image.read_at(entry, skip, out).map_err(|e| Error::corrupt(format!("{} trong ảnh: {e}", entry.path)))
    }
}

impl Contents for Files<'_> {
    type Image<'a>
        = Reader<'a>
    where
        Self: 'a;

    fn image(&self) -> Reader<'_> {
        Reader(self)
    }

    fn entry(&self, _: u32) -> Result<Vec<u8>> {
        Err(Error::Internal("ảnh không có mục CNT"))
    }

    fn boundary(&self, at: u64) -> u64 {
        match self.locate(at) {
            (Entry { data: Data::Packed(packed), .. }, skip) => at - skip % packed.block(),
            _ => at,
        }
    }
}

impl Image {
    /// Giải thư mục game vào `dest` (chưa có, hoặc rỗng), bỏ tệp rác, giữ giờ sửa. Kiểm chỗ trống trước; lỗi hoặc bị huỷ
    /// thì xoá sạch những gì đã ghi.
    ///
    /// # Errors
    /// `dest` đã có tệp, thiếu chỗ, tên tệp Windows không nhận, ảnh hỏng, hoặc người dùng huỷ.
    pub fn extract(&self, dest: &Path, ctx: JobCtx) -> Result<()> {
        let dest = full_path(dest)?;
        if dir_has_entries(&dest)? {
            return Err(Error::invalid(format!("{} đã có tệp bên trong. Chọn một thư mục trống.", dest.display())));
        }
        let existed = dest.is_dir();
        let result = self.extract_into(&dest, ctx);
        if result.is_err() {
            // Dọn hết cỡ; lỗi đáng báo là lỗi đã làm hỏng việc giải.
            let _ = fs::remove_dir_all(&dest);
            if existed {
                let _ = fs::create_dir_all(&dest);
            }
        }
        result
    }

    /// Như [`Self::extract`], nhưng nơi gọi tự dọn khi lỗi.
    pub(super) fn extract_into(&self, dest: &Path, ctx: JobCtx) -> Result<()> {
        self.check_names()?;
        let (dirs, mut entries): (Vec<_>, Vec<_>) = self.entries.iter().partition(|e| e.is_dir());
        // Theo thứ tự trên ổ: đọc một mạch.
        entries.sort_by_key(|e| match &e.data {
            Data::Plain(extents) => extents.first(),
            Data::Packed(packed) => packed.first(),
            Data::Dir => 0,
        });
        let mut at = 0;
        let mut starts = Vec::with_capacity(entries.len());
        let files: Vec<_> = entries
            .iter()
            .map(|e| {
                starts.push(at);
                let file = PackageFile { path: e.path.clone(), size: e.size, place: Place::Image(at) };
                at += e.size;
                file
            })
            .collect();
        ctx.log(format!("Giải {} tệp, {}, vào {}…", files.len(), format_size(at), dest.display()));
        let packed = self.inner.is_some() || entries.iter().any(|e| matches!(e.data, Data::Packed(_)));
        let dirs: Vec<_> = dirs.iter().map(|d| d.path.clone()).collect();
        let from = Files { image: self, entries, starts };
        unpack::extract(&from, &files, &dirs, dest, if packed { 0 } else { PLAIN_READERS }, |_| true, ctx)?;
        pipeline::for_each(
            &from.entries,
            PLAIN_READERS,
            ctx.cancel,
            || Ok(()),
            |(), entry| {
                if let Some(modified) = entry.modified {
                    let path = dest.join(entry.path.replace('/', "\\"));
                    OpenOptions::new().write(true).open(&path).and_then(|f| f.set_modified(modified)).at(&path)?;
                }
                Ok(())
            },
        )?;
        if !self.skipped.is_empty() {
            ctx.log(format!("Bỏ qua {} tệp rác hoặc liên kết trong ảnh.", self.skipped.len()));
        }
        Ok(())
    }
}
