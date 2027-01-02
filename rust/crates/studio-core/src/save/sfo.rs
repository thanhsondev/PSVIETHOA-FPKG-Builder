//! Sửa `param.sfo` của save ngay tại chỗ: cỡ tệp và mọi byte khác giữ nguyên.

use crate::{
    Error, Result,
    bytes::{put_u32, put_u64, u16_at, u32_at, u64_at},
};

const HEADER: usize = 20;
const ROW: usize = 16;
const BINARY: u16 = 0x0004;
const TEXT: u16 = 0x0204;
const INTEGER: u16 = 0x0404;

#[derive(Debug, Clone, PartialEq, Eq)]
struct Field {
    key: String,
    format: u16,
    /// Vị trí dòng mô tả trong tệp.
    row: usize,
    at: usize,
    len: usize,
    room: usize,
}

/// `param.sfo` của một save PS4 hoặc PS5.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SaveSfo {
    raw: Vec<u8>,
    fields: Vec<Field>,
}

impl SaveSfo {
    /// # Errors
    /// Không phải `param.sfo`, hoặc tệp hỏng.
    pub fn parse(raw: Vec<u8>) -> Result<Self> {
        let bad = |why: &str| Error::corrupt(format!("param.sfo không đọc được: {why}."));
        if raw.len() < HEADER || !raw.starts_with(b"\0PSF") {
            return Err(bad("sai định dạng"));
        }
        if u32_at(&raw, 4) != 0x0101 {
            return Err(bad("phiên bản lạ"));
        }
        let [keys, values, count] = [8, 12, 16].map(|at| u32_at(&raw, at) as usize);
        if !(1..=32).contains(&count) || HEADER + count * ROW > raw.len() {
            return Err(bad("số mục bất thường"));
        }
        let mut fields = Vec::with_capacity(count);
        for row in (0..count).map(|i| HEADER + i * ROW) {
            let name = raw.get(keys + usize::from(u16_at(&raw, row))..).ok_or_else(|| bad("tệp bị cụt"))?;
            let end = name.iter().position(|b| *b == 0).ok_or_else(|| bad("tên mục không có điểm cuối"))?;
            let key = String::from_utf8_lossy(&name[..end]).into_owned();
            let (len, room, at) = (u32_at(&raw, row + 4) as usize, u32_at(&raw, row + 8) as usize, values + u32_at(&raw, row + 12) as usize);
            if at + room > raw.len() || len > room {
                return Err(bad(&format!("mục {key} vượt khỏi tệp")));
            }
            fields.push(Field { key, format: u16_at(&raw, row + 2), row, at, len, room });
        }
        Ok(Self { raw, fields })
    }

    #[must_use]
    pub fn bytes(&self) -> &[u8] {
        &self.raw
    }

    fn field(&self, key: &str) -> Option<&Field> {
        self.fields.iter().find(|f| f.key == key)
    }

    fn need(&self, key: &str) -> Result<&Field> {
        self.field(key).ok_or_else(|| Error::invalid(format!("param.sfo không có {key}: không phải save PS4 / PS5?")))
    }

    /// Dữ liệu đang dùng của một mục.
    pub(super) fn data(&self, key: &str) -> Option<&[u8]> {
        self.field(key).map(|f| &self.raw[f.at..f.at + f.len])
    }

    pub(super) fn offset(&self, key: &str) -> Option<usize> {
        self.field(key).map(|f| f.at)
    }

    #[must_use]
    pub fn text(&self, key: &str) -> Option<String> {
        let f = self.field(key).filter(|f| matches!(f.format, BINARY | TEXT))?;
        let raw = &self.raw[f.at..f.at + f.room];
        Some(String::from_utf8_lossy(raw.split(|b| *b == 0).next().unwrap_or_default()).into_owned())
    }

    /// PS4 lưu dạng số, PS5 dạng byte; đều là 8 byte.
    #[must_use]
    pub fn account(&self) -> Option<u64> {
        self.field("ACCOUNT_ID").filter(|f| f.room >= 8).map(|f| u64_at(&self.raw, f.at))
    }

    #[must_use]
    pub fn is_ps5(&self) -> bool {
        self.field("ACCOUNT_ID").is_some_and(|f| f.format == BINARY)
    }

    pub(super) fn set_account(&mut self, account: u64) -> Result<()> {
        let &Field { row, at, room, format, .. } = self.need("ACCOUNT_ID")?;
        if room < 8 || !matches!(format, INTEGER | BINARY) {
            return Err(Error::corrupt("Mục ACCOUNT_ID của param.sfo có dạng lạ."));
        }
        put_u64(&mut self.raw, at, account);
        if format == INTEGER {
            self.set_len(row, 8);
        }
        Ok(())
    }

    pub(super) fn set_text(&mut self, key: &str, value: &str) -> Result<()> {
        let &Field { row, at, room, format, .. } = self.need(key)?;
        if !matches!(format, BINARY | TEXT) {
            return Err(Error::corrupt(format!("Mục {key} của param.sfo không phải dạng chữ.")));
        }
        if value.len() >= room {
            return Err(Error::invalid(format!("{key} \"{value}\" dài {} byte, chỗ trong param.sfo chỉ có {room}.", value.len())));
        }
        self.raw[at..at + room].fill(0);
        self.raw[at..at + value.len()].copy_from_slice(value.as_bytes());
        self.set_len(row, value.len() + 1);
        Ok(())
    }

    pub(super) fn set_u64(&mut self, key: &str, value: u64) -> Result<()> {
        let &Field { at, room, .. } = self.need(key)?;
        if room < 8 {
            return Err(Error::corrupt(format!("Mục {key} của param.sfo quá ngắn.")));
        }
        put_u64(&mut self.raw, at, value);
        Ok(())
    }

    fn set_len(&mut self, row: usize, len: usize) {
        // `len` không vượt `room`, vốn đọc từ một số 32 bit.
        put_u32(&mut self.raw, row + 4, u32::try_from(len).unwrap_or(u32::MAX));
        if let Some(f) = self.fields.iter_mut().find(|f| f.row == row) {
            f.len = len;
        }
    }
}

#[cfg(test)]
pub(super) mod tests {
    use super::*;

    /// Ghép một `param.sfo` từ (tên, dạng, dữ liệu, chỗ dành sẵn).
    pub(in crate::save) fn build(fields: &[(&str, u16, &[u8], usize)]) -> Vec<u8> {
        let (mut rows, mut keys, mut values) = (Vec::new(), Vec::new(), Vec::new());
        for (key, format, data, room) in fields {
            rows.extend(u16::try_from(keys.len()).expect("ngắn").to_le_bytes());
            rows.extend(format.to_le_bytes());
            for n in [data.len(), *room, values.len()] {
                rows.extend(u32::try_from(n).expect("ngắn").to_le_bytes());
            }
            keys.extend(key.as_bytes());
            keys.push(0);
            values.extend(*data);
            values.resize(values.len() + room - data.len(), 0);
        }
        keys.resize(keys.len().next_multiple_of(4), 0);
        let mut out = b"\0PSF\x01\x01\0\0".to_vec();
        for n in [HEADER + rows.len(), HEADER + rows.len() + keys.len(), fields.len()] {
            out.extend(u32::try_from(n).expect("ngắn").to_le_bytes());
        }
        out.extend(rows);
        out.extend(keys);
        out.extend(values);
        out
    }

    pub(in crate::save) fn ps4() -> Vec<u8> {
        build(&[("ACCOUNT_ID", INTEGER, &7u64.to_le_bytes(), 8), ("TITLE_ID", TEXT, b"CUSA00001\0", 12), ("X", BINARY, b"abc", 8)])
    }

    #[test]
    fn edits_touch_only_their_own_bytes() {
        let before = ps4();
        let mut sfo = SaveSfo::parse(before.clone()).expect("đọc");
        assert!(!sfo.is_ps5());
        sfo.set_account(0x1122_3344_5566_7788).expect("sửa");
        sfo.set_text("TITLE_ID", "CUSA9").expect("sửa");
        assert_eq!((sfo.account(), sfo.text("TITLE_ID").as_deref()), (Some(0x1122_3344_5566_7788), Some("CUSA9")));
        let again = SaveSfo::parse(sfo.bytes().to_vec()).expect("đọc lại");
        assert_eq!(again, sfo);
        assert_eq!(again.data("TITLE_ID"), Some(&b"CUSA9\0"[..]));
        assert_eq!(again.data("X"), Some(&b"abc"[..]));
        sfo.set_account(7).expect("sửa");
        sfo.set_text("TITLE_ID", "CUSA00001").expect("sửa");
        assert_eq!(sfo.bytes(), before);
    }

    #[test]
    fn values_that_do_not_fit_are_refused() {
        let mut sfo = SaveSfo::parse(ps4()).expect("đọc");
        assert!(sfo.set_text("TITLE_ID", "123456789012").is_err());
        assert!(sfo.set_text("ACCOUNT_ID", "x").is_err());
        assert!(sfo.set_text("KHONG_CO", "x").is_err());
        assert_eq!(sfo.bytes(), ps4());
    }

    #[test]
    fn damaged_files_never_panic() {
        let good = ps4();
        for cut in 0..good.len() {
            assert!(SaveSfo::parse(good[..cut].to_vec()).is_err(), "{cut}");
        }
        for at in 0..good.len() {
            for flip in [0x01, 0x80, 0xFF] {
                let mut bad = good.clone();
                bad[at] ^= flip;
                if let Ok(mut sfo) = SaveSfo::parse(bad) {
                    let _ = (sfo.account(), sfo.text("TITLE_ID"), sfo.set_account(1), sfo.set_text("TITLE_ID", "CUSA1"));
                }
            }
        }
    }
}
