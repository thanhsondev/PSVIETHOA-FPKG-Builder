//! `param.sfo`: tên game, mã, phiên bản. Mục không sửa giữ nguyên từng byte.

use crate::{
    Error, Result,
    bytes::{put_u16, put_u32, u16_at, u32_at},
    text::hex_upper,
};

const MAGIC: &[u8; 4] = b"\0PSF";
const HEADER: usize = 20;
const ROW: usize = 16;
/// Chuỗi mới thêm được chừa chừng này để máy ghi đè về sau.
const STRING_ROOM: usize = 128;
const HEX_KEYS: [&str; 5] = ["ATTRIBUTE", "ATTRIBUTE2", "DOWNLOAD_DATA_SIZE", "SYSTEM_VER", "PARENTAL_LEVEL_FLAGS"];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Format {
    Binary,
    Text,
    Integer,
}

impl Format {
    fn code(self) -> u16 {
        match self {
            Self::Binary => 0x0004,
            Self::Text => 0x0204,
            Self::Integer => 0x0404,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Entry {
    pub key: String,
    pub format: Format,
    /// Chỗ dành sẵn trong tệp, không nhỏ hơn dữ liệu.
    room: usize,
    data: Vec<u8>,
}

impl Entry {
    /// Số byte tối đa đang dành cho giá trị này.
    #[must_use]
    pub fn room(&self) -> usize {
        self.room
    }

    /// Giá trị dạng chữ để hiện và sửa.
    #[must_use]
    pub fn text(&self) -> String {
        match (self.format, self.data.first_chunk::<4>()) {
            (Format::Integer, Some(raw)) => {
                let v = u32::from_le_bytes(*raw);
                if HEX_KEYS.contains(&self.key.as_str()) { format!("0x{v:08X}") } else { v.to_string() }
            }
            (Format::Text, _) => String::from_utf8_lossy(self.data.split(|b| *b == 0).next().unwrap_or_default()).into_owned(),
            _ => hex_upper(&self.data),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Sfo {
    pub entries: Vec<Entry>,
}

impl Sfo {
    /// # Errors
    /// Không phải `param.sfo`, hoặc tệp hỏng.
    pub fn parse(raw: &[u8]) -> Result<Self> {
        let bad = || Error::corrupt("param.sfo bị hỏng.");
        if !raw.starts_with(MAGIC) || raw.len() < HEADER {
            return Err(Error::invalid("Đây không phải tệp param.sfo."));
        }
        let (keys, values, count) = (u32_at(raw, 8) as usize, u32_at(raw, 12) as usize, u32_at(raw, 16) as usize);
        let rows = raw.get(HEADER..HEADER + count.min(0x1_0000) * ROW).ok_or_else(bad)?;
        let entries = rows.as_chunks::<ROW>().0.iter().map(|row| {
            let key = raw.get(keys + usize::from(u16_at(row, 0))..)?;
            let key = &key[..key.iter().position(|b| *b == 0)?];
            let (used, room, at) = (u32_at(row, 4) as usize, u32_at(row, 8) as usize, values + u32_at(row, 12) as usize);
            let data = raw.get(at..at + room)?.get(..used)?.to_vec();
            let format = match u16_at(row, 2) {
                0x0204 => Format::Text,
                0x0404 if used == 4 => Format::Integer,
                _ => Format::Binary,
            };
            Some(Entry { key: String::from_utf8_lossy(key).into_owned(), format, room, data })
        });
        Ok(Self { entries: entries.collect::<Option<_>>().ok_or_else(bad)? })
    }

    #[must_use]
    pub fn get(&self, key: &str) -> Option<String> {
        self.entries.iter().find(|e| e.key == key).map(Entry::text)
    }

    /// Chuỗi rỗng khi không có.
    #[must_use]
    pub fn text(&self, key: &str) -> String {
        self.get(key).unwrap_or_default()
    }

    /// Sửa một mục đã có; chuỗi dài hơn chỗ cũ thì nới chỗ ra.
    ///
    /// # Errors
    /// Không có khoá đó, hoặc giá trị không hợp kiểu.
    pub fn set(&mut self, key: &str, text: &str) -> Result<()> {
        let entry = self.entries.iter_mut().find(|e| e.key == key).ok_or_else(|| Error::invalid(format!("param.sfo thiếu {key}.")))?;
        entry.data = encode(entry.format, text, key)?;
        if entry.data.len() > entry.room {
            entry.room = entry.data.len().next_multiple_of(4);
        }
        Ok(())
    }

    /// # Errors
    /// Tên khoá sai, đã có, hoặc giá trị không hợp kiểu.
    pub fn add(&mut self, key: &str, format: Format, text: &str) -> Result<()> {
        let key = key.trim().to_ascii_uppercase();
        if !(1..=64).contains(&key.len()) || !key.bytes().all(|b| b.is_ascii_uppercase() || b.is_ascii_digit() || b == b'_') {
            return Err(Error::invalid("Tên khoá chỉ gồm A-Z, 0-9 và dấu _."));
        }
        if self.get(&key).is_some() {
            return Err(Error::invalid(format!("Khoá {key} đã có.")));
        }
        let data = encode(format, text, &key)?;
        let room = data.len().next_multiple_of(4).max(if format == Format::Text { STRING_ROOM } else { 0 });
        self.entries.push(Entry { key, format, room, data });
        Ok(())
    }

    /// Đặt thẳng một mục như chương trình của Sony ghi: mục cũ bị bỏ, không kiểm tra gì thêm.
    pub(super) fn put(&mut self, key: &str, format: Format, data: Vec<u8>, room: usize) {
        self.remove(key);
        self.entries.push(Entry { key: key.to_owned(), format, room, data });
    }

    /// 0 khi không có hoặc không phải số.
    pub(super) fn integer(&self, key: &str) -> u32 {
        self.entries.iter().find(|e| e.key == key && e.format == Format::Integer).and_then(|e| e.data.first_chunk()).map_or(0, |raw| u32::from_le_bytes(*raw))
    }

    pub fn remove(&mut self, key: &str) -> bool {
        let before = self.entries.len();
        self.entries.retain(|e| e.key != key);
        self.entries.len() < before
    }

    /// Khoá phải xếp theo thứ tự byte: máy tìm khoá bằng cách chia đôi.
    #[must_use]
    #[expect(clippy::cast_possible_truncation, reason = "param.sfo chỉ vài KB")]
    pub fn to_bytes(&self) -> Vec<u8> {
        let mut entries: Vec<_> = self.entries.iter().collect();
        entries.sort_by(|a, b| a.key.cmp(&b.key));
        let keys = HEADER + entries.len() * ROW;
        let values = (keys + entries.iter().map(|e| e.key.len() + 1).sum::<usize>()).next_multiple_of(4);
        let mut out = vec![0u8; values + entries.iter().map(|e| e.room).sum::<usize>()];
        out[..4].copy_from_slice(MAGIC);
        put_u32(&mut out, 4, 0x0101);
        put_u32(&mut out, 8, keys as u32);
        put_u32(&mut out, 12, values as u32);
        put_u32(&mut out, 16, entries.len() as u32);
        let (mut key_at, mut value_at) = (0, 0);
        for (i, e) in entries.into_iter().enumerate() {
            let row = &mut out[HEADER + i * ROW..][..ROW];
            put_u16(row, 0, key_at as u16);
            put_u16(row, 2, e.format.code());
            put_u32(row, 4, e.data.len() as u32);
            put_u32(row, 8, e.room as u32);
            put_u32(row, 12, value_at as u32);
            out[keys + key_at..][..e.key.len()].copy_from_slice(e.key.as_bytes());
            out[values + value_at..][..e.data.len()].copy_from_slice(&e.data);
            key_at += e.key.len() + 1;
            value_at += e.room;
        }
        out
    }
}

fn encode(format: Format, text: &str, key: &str) -> Result<Vec<u8>> {
    match format {
        Format::Integer => {
            let t = text.trim();
            let v = t.strip_prefix("0x").or_else(|| t.strip_prefix("0X")).map_or_else(|| t.parse(), |hex| u32::from_str_radix(hex, 16));
            v.map(|v| v.to_le_bytes().to_vec()).map_err(|_| Error::invalid(format!("{key}: cần một số, ví dụ 12 hoặc 0x0000000C.")))
        }
        Format::Text if text.contains('\0') => Err(Error::invalid(format!("{key}: chuỗi có ký tự NUL."))),
        Format::Text => Ok([text.as_bytes(), &[0]].concat()),
        Format::Binary => {
            let hex: Vec<_> = text.bytes().filter(|b| *b != b' ').collect();
            let digit = |b: u8| char::from(b).to_digit(16).and_then(|d| u8::try_from(d).ok());
            let bytes = hex.chunks(2).map(|p| Some(digit(p[0])? << 4 | digit(*p.get(1)?)?)).collect::<Option<_>>();
            bytes.ok_or_else(|| Error::invalid(format!("{key}: dữ liệu nhị phân phải là chuỗi hex.")))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample() -> Sfo {
        let mut s = Sfo { entries: Vec::new() };
        s.add("title", Format::Text, "Trò chơi").expect("thêm");
        s.add("ATTRIBUTE", Format::Integer, "0x20").expect("thêm");
        s.add("APP_VER", Format::Text, "01.00").expect("thêm");
        s.add("RAW", Format::Binary, "00 ff").expect("thêm");
        s
    }

    #[test]
    fn round_trip_sorts_keys_and_keeps_values() {
        let raw = sample().to_bytes();
        let back = Sfo::parse(&raw).expect("đọc");
        assert_eq!(
            back.entries.iter().map(|e| (e.key.as_str(), e.text())).collect::<Vec<_>>(),
            [("APP_VER", "01.00".to_owned()), ("ATTRIBUTE", "0x00000020".to_owned()), ("RAW", "00FF".to_owned()), ("TITLE", "Trò chơi".to_owned())]
        );
        assert_eq!(back.to_bytes(), raw);
    }

    #[test]
    fn values_grow_and_are_checked() {
        let mut s = sample();
        let long = "x".repeat(300);
        s.set("TITLE", &long).expect("sửa");
        assert_eq!(Sfo::parse(&s.to_bytes()).expect("đọc").text("TITLE"), long);
        assert!(s.set("KHONG_CO", "1").is_err());
        assert!(s.set("ATTRIBUTE", "abc").is_err());
        assert!(s.set("RAW", "0").is_err());
        assert!(s.add("TITLE", Format::Text, "").is_err());
        assert!(s.remove("RAW") && !s.remove("RAW"));
    }

    #[test]
    fn cut_files_are_errors() {
        let raw = sample().to_bytes();
        for n in 0..raw.len() {
            assert!(Sfo::parse(&raw[..n]).is_err(), "{n}");
        }
    }
}
