//! Sửa một tệp nhỏ ngay trên PS5: đọc về, giữ nguyên bảng mã và kiểu xuống dòng, thay tệp cũ mà không bao giờ để mất nó.

use std::io::Cursor;

use jiff::Timestamp;

use super::ftp::{self, Client, Entry};
use crate::{Error, Result};

/// Lớn hơn mức này thì chỉ xem phần đầu, không sửa.
pub const LIMIT: u64 = 1 << 20;
const TEMP: &str = ".vhnew";
const OLD: &str = ".vhold";

// ── chữ ──

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Encoding {
    Utf8,
    Utf8Bom,
    Utf16Le,
    Utf16Be,
    /// Mỗi byte một chữ, cho tệp không phải Unicode: đọc rồi ghi lại không đổi byte nào.
    Latin1,
}

impl Encoding {
    #[must_use]
    pub fn name(self) -> &'static str {
        match self {
            Self::Utf8 => "UTF-8",
            Self::Utf8Bom => "UTF-8 có BOM",
            Self::Utf16Le => "UTF-16 LE",
            Self::Utf16Be => "UTF-16 BE",
            Self::Latin1 => "Latin-1",
        }
    }

    fn mark(self) -> &'static [u8] {
        match self {
            Self::Utf8Bom => &[0xEF, 0xBB, 0xBF],
            Self::Utf16Le => &[0xFF, 0xFE],
            Self::Utf16Be => &[0xFE, 0xFF],
            Self::Utf8 | Self::Latin1 => &[],
        }
    }
}

/// Một tệp chữ đã đọc. [`Text::text`] luôn xuống dòng bằng `\n`; kiểu xuống dòng thật được nhớ riêng cho từng dòng.
#[derive(Debug, Clone)]
pub struct Text {
    pub text: String,
    pub encoding: Encoding,
    /// `endings[i]` đứng sau dòng thứ `i`.
    endings: Vec<&'static str>,
    /// Kiểu xuống dòng của phần lớn tệp, dùng cho dòng mới.
    main: &'static str,
}

fn split(raw: &str) -> (String, Vec<&'static str>) {
    let (mut text, mut endings) = (String::with_capacity(raw.len()), Vec::new());
    let mut chars = raw.chars().peekable();
    while let Some(c) = chars.next() {
        match c {
            '\r' if chars.next_if_eq(&'\n').is_some() => endings.push("\r\n"),
            '\r' => endings.push("\r"),
            '\n' => endings.push("\n"),
            _ => {
                text.push(c);
                continue;
            }
        }
        text.push('\n');
    }
    (text, endings)
}

impl Text {
    /// `None`: tệp nhị phân.
    #[must_use]
    pub fn decode(raw: &[u8]) -> Option<Self> {
        let marked = [Encoding::Utf8Bom, Encoding::Utf16Le, Encoding::Utf16Be].into_iter().find(|e| raw.starts_with(e.mark()));
        let body = &raw[marked.map_or(0, |e| e.mark().len())..];
        let (encoding, decoded) = match marked {
            Some(e @ (Encoding::Utf16Le | Encoding::Utf16Be)) => {
                let (pairs, rest) = body.as_chunks::<2>();
                let units: Vec<u16> = pairs.iter().map(|p| if e == Encoding::Utf16Le { u16::from_le_bytes(*p) } else { u16::from_be_bytes(*p) }).collect();
                (e, String::from_utf16(&units).ok().filter(|_| rest.is_empty())?)
            }
            _ if body.contains(&0) => return None,
            _ => match (std::str::from_utf8(body), marked) {
                (Ok(text), e) => (e.unwrap_or(Encoding::Utf8), text.to_owned()),
                // Có BOM mà ruột hỏng: coi cả BOM là chữ một byte, để ghi lại vẫn y nguyên.
                (Err(_), _) => (Encoding::Latin1, raw.iter().copied().map(char::from).collect()),
            },
        };
        let (text, endings) = split(&decoded);
        let most = |wanted: &str| endings.iter().filter(|e| **e == wanted).count();
        let main = ["\n", "\r\n", "\r"].into_iter().rev().max_by_key(|e| most(e)).filter(|_| !endings.is_empty()).unwrap_or("\n");
        Some(Self { text, encoding, endings, main })
    }

    #[must_use]
    pub fn ending_name(&self) -> &'static str {
        match (self.endings.iter().any(|e| *e != self.main), self.main) {
            (true, _) => "xuống dòng lẫn lộn",
            (false, "\r\n") => "CRLF",
            (false, "\r") => "CR",
            (false, _) => "LF",
        }
    }

    /// Bản đã sửa thành byte. Dòng không đụng tới giữ đúng kiểu xuống dòng cũ, dòng mới theo kiểu chung của tệp.
    ///
    /// # Errors
    /// Có chữ mà bảng mã của tệp không ghi được.
    pub fn encode(&self, edited: &str) -> Result<Vec<u8>> {
        let edited = split(edited).0;
        let (old, new): (Vec<&str>, Vec<&str>) = (self.text.split('\n').collect(), edited.split('\n').collect());
        let most = old.len().min(new.len());
        let head = old.iter().zip(&new).take_while(|(a, b)| a == b).count();
        let tail = old.iter().rev().zip(new.iter().rev()).take_while(|(a, b)| a == b).count().min(most - head);
        let mut out = String::with_capacity(edited.len() + new.len());
        for (i, line) in new.iter().enumerate() {
            out.push_str(line);
            if i + 1 == new.len() {
                break;
            }
            let same = if i < head {
                Some(i)
            } else if i >= new.len() - tail {
                Some(i + old.len() - new.len())
            } else {
                None
            };
            out.push_str(same.and_then(|i| self.endings.get(i)).copied().unwrap_or(self.main));
        }
        let mut raw = self.encoding.mark().to_vec();
        match self.encoding {
            Encoding::Utf8 | Encoding::Utf8Bom => raw.extend_from_slice(out.as_bytes()),
            Encoding::Utf16Le => raw.extend(out.encode_utf16().flat_map(u16::to_le_bytes)),
            Encoding::Utf16Be => raw.extend(out.encode_utf16().flat_map(u16::to_be_bytes)),
            Encoding::Latin1 => {
                for c in out.chars() {
                    raw.push(u8::try_from(c).map_err(|_| Error::invalid(format!("Tệp này không dùng Unicode nên không ghi được chữ \"{c}\".")))?);
                }
            }
        }
        Ok(raw)
    }
}

// ── đọc, ghi trên PS5 ──

/// Dấu để biết tệp trên PS5 có bị ai khác đổi từ lúc mở không.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Stamp {
    size: u64,
    modified: Option<Timestamp>,
}

impl Stamp {
    fn of(entry: &Entry) -> Self {
        Self { size: entry.size, modified: entry.modified }
    }
}

#[derive(Debug)]
pub struct Loaded {
    /// Cả tệp, hoặc [`LIMIT`] byte đầu.
    pub data: Vec<u8>,
    pub size: u64,
    pub stamp: Stamp,
}

#[derive(Debug, PartialEq, Eq)]
pub enum Saving {
    Done(Stamp),
    /// Tệp trên PS5 đã khác lúc mở; chưa ghi gì.
    Changed,
}

pub fn load(client: &mut Client, path: &str) -> Result<Loaded> {
    let entry = client.stat(path)?.ok_or_else(|| Error::invalid(format!("Trên PS5 không còn {path}")))?;
    let mut data = Vec::new();
    if entry.size > LIMIT {
        client.download_range(path, 0, LIMIT, |block| {
            data.extend_from_slice(block);
            Ok(())
        })?;
    } else {
        let mut into = Cursor::new(Vec::new());
        client.download(path, &mut into, 0, |_| {})?;
        data = into.into_inner();
        if data.len() as u64 != entry.size {
            return Err(Error::Ftp { code: 0, message: format!("Mới đọc được {} / {} byte của {path}.", data.len(), entry.size) });
        }
    }
    Ok(Loaded { data, size: entry.size, stamp: Stamp::of(&entry) })
}

/// Quyền dạng `-rw-r--r--` hoặc số bát phân.
fn mode(entry: &Entry) -> Option<u32> {
    ftp::permissions_to_mode(&entry.permissions).or_else(|| u32::from_str_radix(&entry.permissions, 8).ok().filter(|m| *m > 0)).map(|m| m & 0o777)
}

/// Thay `path` bằng `data`: đẩy lên tên tạm, kiểm cỡ, rồi mới đổi tên đè lên. Đứt ở bước nào thì tệp cũ vẫn còn nguyên.
///
/// `opened`: dấu lúc mở; `None` là ghi đè dù tệp đã bị đổi. `connect` được gọi lại nếu phải nối lại để trả tệp cũ về chỗ.
pub fn save(connect: &dyn Fn() -> Result<Client>, path: &str, data: &[u8], opened: Option<Stamp>) -> Result<Saving> {
    let mut client = connect()?;
    let before = client.stat(path)?;
    if opened.is_some() && opened != before.as_ref().map(Stamp::of) {
        return Ok(Saving::Changed);
    }
    let temp = format!("{path}{TEMP}");
    let sent = client.upload(&mut Cursor::new(data), &temp, 0, |_| {}).and_then(|_| client.size(&temp));
    let problem = match sent {
        Ok(Some(size)) if size == data.len() as u64 => None,
        Ok(size) => Some(Error::Ftp { code: 0, message: format!("PS5 chỉ nhận {} / {} byte.", size.unwrap_or(0), data.len()) }),
        Err(e) => Some(e),
    };
    if let Some(e) = problem {
        // Dọn được thì dọn; không thì lần lưu sau ghi đè lên chính tệp tạm này.
        if client.delete(&temp).is_err()
            && let Ok(mut fresh) = connect()
        {
            let _ = fresh.delete(&temp);
        }
        return Err(Error::invalid(format!("Chưa lưu được, tệp cũ trên PS5 vẫn nguyên: {e}")));
    }
    if let Some(mode) = before.as_ref().and_then(mode) {
        client.chmod(&temp, mode).map_err(|e| Error::invalid(format!("Chưa lưu được, tệp cũ trên PS5 vẫn nguyên: {e}")))?;
    }
    match client.rename(&temp, path) {
        Ok(()) => {}
        // Máy chủ không cho đổi tên đè lên tệp có sẵn: dời tệp cũ sang bên rồi thử lại.
        Err(Error::Ftp { code: 500.., .. }) if before.is_some() => swap(connect, &mut client, &temp, path)?,
        Err(e) => return Err(Error::invalid(format!("Đã đẩy lên {temp} nhưng không chắc đã thay được tệp cũ: {e}"))),
    }
    let after = client.stat(path)?.ok_or_else(|| Error::invalid(format!("Lưu xong nhưng không thấy {path} trên PS5")))?;
    Ok(Saving::Done(Stamp::of(&after)))
}

fn swap(connect: &dyn Fn() -> Result<Client>, client: &mut Client, temp: &str, path: &str) -> Result<()> {
    let old = format!("{path}{OLD}");
    client.rename(path, &old)?;
    let Err(e) = client.rename(temp, path) else { return client.delete(&old) };
    let back = |c: &mut Client| matches!(c.size(path), Ok(Some(_))) || c.rename(&old, path).is_ok();
    if back(client) || connect().is_ok_and(|mut fresh| back(&mut fresh)) {
        return Err(Error::invalid(format!("Chưa thay được tệp cũ: {e}")));
    }
    Err(Error::invalid(format!("Đứt kết nối giữa lúc thay tệp: {e}. Bản cũ nằm ở {old}, bản mới ở {temp}.")))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn text(raw: &[u8]) -> Text {
        Text::decode(raw).expect("chữ")
    }

    fn utf16(s: &str, big: bool) -> Vec<u8> {
        let mark = if big { [0xFE, 0xFF] } else { [0xFF, 0xFE] };
        mark.into_iter().chain(s.encode_utf16().flat_map(|u| if big { u.to_be_bytes() } else { u.to_le_bytes() })).collect()
    }

    #[test]
    fn unchanged_files_come_back_byte_for_byte() {
        let cases: &[(&[u8], Encoding, &str)] = &[
            (b"", Encoding::Utf8, "LF"),
            ("một dòng".as_bytes(), Encoding::Utf8, "LF"),
            (b"a\r\nb\r\n", Encoding::Utf8, "CRLF"),
            (b"a\rb\r", Encoding::Utf8, "CR"),
            (b"a\nb\r\nc\rd\n\r\n\n", Encoding::Utf8, "xuống dòng lẫn lộn"),
            (b"\xEF\xBB\xBF[x]\r\ny=1", Encoding::Utf8Bom, "CRLF"),
            (&utf16("Chữ Việt 🎮\r\nhai", false), Encoding::Utf16Le, "CRLF"),
            (&utf16("Chữ Việt 🎮\nhai\n", true), Encoding::Utf16Be, "LF"),
            (b"caf\xE9\x80\r\n", Encoding::Latin1, "CRLF"),
            (b"\xEF\xBB\xBF\xFF\n", Encoding::Latin1, "LF"),
        ];
        for (raw, encoding, ending) in cases {
            let t = text(raw);
            assert_eq!((t.encoding, t.ending_name()), (*encoding, *ending), "{raw:?}");
            assert!(!t.text.contains('\r'));
            assert_eq!(t.encode(&t.text).expect("ghi"), *raw, "{raw:?}");
        }
    }

    #[test]
    fn binary_files_are_not_text() {
        assert!(Text::decode(b"\x7FELF\0\0").is_none());
        assert!(Text::decode(b"\xFF\xFEabc").is_none(), "UTF-16 lẻ byte");
        assert!(Text::decode(&[0xFF, 0xFE, 0x00, 0xD8]).is_none(), "UTF-16 cụt cặp");
    }

    #[test]
    fn new_lines_follow_the_file_and_old_lines_keep_theirs() {
        let t = text(b"a\r\nb\r\nc\n");
        assert_eq!(t.encode("a\nmoi\nb\nc\n").expect("ghi"), b"a\r\nmoi\r\nb\r\nc\n");
        assert_eq!(t.encode("a\nb\r\nc\nthem\n").expect("ghi"), b"a\r\nb\r\nc\nthem\r\n");
        assert_eq!(t.encode("a\nc\n").expect("ghi"), b"a\r\nc\n");
        assert_eq!(t.encode("").expect("ghi"), b"");
        assert_eq!(text(b"a\na\na\r\n").encode("a\na\n").expect("ghi"), b"a\na\n");
        assert_eq!(text(b"").encode("x\ny").expect("ghi"), b"x\ny");
    }

    #[test]
    fn letters_the_file_cannot_hold_are_refused() {
        let t = text(b"caf\xE9");
        assert_eq!(t.encode("caf\u{E9}\u{E0}").expect("ghi"), b"caf\xE9\xE0");
        assert!(t.encode("chữ").is_err());
    }
}
