//! JSON giữ nguyên thứ tự khoá và chữ số, ghi ra đúng như `json.dumps(indent=2, ensure_ascii=False)` của Python:
//! param.json và playgo-scenario.json trong gói phải giống bản do script của bộ công cụ SDK ghi.

use std::fmt::Write as _;

#[derive(Debug, Clone, PartialEq)]
pub enum Json {
    Null,
    Bool(bool),
    /// Chữ số đúng như trong file.
    Num(String),
    Str(String),
    Arr(Vec<Json>),
    Obj(Vec<(String, Json)>),
}

impl From<&str> for Json {
    fn from(s: &str) -> Self {
        Self::Str(s.to_owned())
    }
}

impl From<i64> for Json {
    fn from(n: i64) -> Self {
        Self::Num(n.to_string())
    }
}

impl Json {
    pub fn obj<const N: usize>(items: [(&str, Self); N]) -> Self {
        Self::Obj(items.into_iter().map(|(k, v)| (k.to_owned(), v)).collect())
    }

    #[must_use]
    pub fn get(&self, key: &str) -> Option<&Self> {
        match self {
            Self::Obj(items) => items.iter().find(|(k, _)| k == key).map(|(_, v)| v),
            _ => None,
        }
    }

    pub fn get_mut(&mut self, key: &str) -> Option<&mut Self> {
        match self {
            Self::Obj(items) => items.iter_mut().find(|(k, _)| k == key).map(|(_, v)| v),
            _ => None,
        }
    }

    /// Khoá có sẵn giữ nguyên chỗ, khoá mới nằm cuối (như `dict`).
    pub fn set(&mut self, key: &str, value: Self) {
        if let Some(old) = self.get_mut(key) {
            *old = value;
        } else if let Self::Obj(items) = self {
            items.push((key.to_owned(), value));
        }
    }

    pub fn remove(&mut self, key: &str) -> bool {
        let Self::Obj(items) = self else { return false };
        let before = items.len();
        items.retain(|(k, _)| k != key);
        items.len() != before
    }

    #[must_use]
    pub fn is_obj(&self) -> bool {
        matches!(self, Self::Obj(_))
    }

    #[must_use]
    pub fn as_str(&self) -> Option<&str> {
        match self {
            Self::Str(s) => Some(s),
            _ => None,
        }
    }

    #[must_use]
    pub fn as_arr(&self) -> Option<&[Self]> {
        match self {
            Self::Arr(items) => Some(items),
            _ => None,
        }
    }

    /// Chỉ số nguyên viết thẳng; `1.0` không phải số nguyên.
    #[must_use]
    pub fn as_int(&self) -> Option<i64> {
        match self {
            Self::Num(raw) => raw.parse().ok(),
            _ => None,
        }
    }

    pub fn str_at(&self, key: &str) -> Option<&str> {
        self.get(key).and_then(Self::as_str)
    }

    /// Chấp nhận BOM, dấu phẩy thừa và chú thích: param.json sửa tay hay có.
    pub fn parse(bytes: &[u8]) -> Result<Self, String> {
        let bytes = bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(bytes);
        let text = std::str::from_utf8(bytes).map_err(|_| "không phải UTF-8".to_owned())?;
        let mut p = Parser { text, at: 0, depth: 0 };
        let value = p.value()?;
        p.space()?;
        if p.at == text.len() { Ok(value) } else { Err(p.error("có chữ thừa ở cuối")) }
    }

    #[must_use]
    pub fn to_python(&self) -> String {
        let mut out = String::new();
        self.write(&mut out, 0);
        out
    }

    fn write(&self, out: &mut String, level: usize) {
        let pad = |out: &mut String, level: usize| out.extend(std::iter::repeat_n(' ', level * 2));
        match self {
            Self::Null => out.push_str("null"),
            Self::Bool(b) => out.push_str(if *b { "true" } else { "false" }),
            Self::Num(raw) if raw.contains(['.', 'e', 'E']) => out.push_str(&raw.parse().map_or_else(|_| raw.clone(), python_float)),
            Self::Num(raw) => out.push_str(raw),
            Self::Str(s) => write_str(out, s),
            Self::Arr(items) if items.is_empty() => out.push_str("[]"),
            Self::Arr(items) => {
                out.push_str("[\n");
                for (i, item) in items.iter().enumerate() {
                    if i > 0 {
                        out.push_str(",\n");
                    }
                    pad(out, level + 1);
                    item.write(out, level + 1);
                }
                out.push('\n');
                pad(out, level);
                out.push(']');
            }
            Self::Obj(items) if items.is_empty() => out.push_str("{}"),
            Self::Obj(items) => {
                out.push_str("{\n");
                for (i, (key, value)) in items.iter().enumerate() {
                    if i > 0 {
                        out.push_str(",\n");
                    }
                    pad(out, level + 1);
                    write_str(out, key);
                    out.push_str(": ");
                    value.write(out, level + 1);
                }
                out.push('\n');
                pad(out, level);
                out.push('}');
            }
        }
    }
}

fn write_str(out: &mut String, s: &str) {
    out.push('"');
    for c in s.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            '\u{8}' => out.push_str("\\b"),
            '\u{c}' => out.push_str("\\f"),
            c if c < ' ' => {
                // Ghi vào String không bao giờ lỗi.
                let _ = write!(out, "\\u{:04x}", u32::from(c));
            }
            c => out.push(c),
        }
    }
    out.push('"');
}

/// `repr()` của số thực: dạng thường khi 1e-4 ≤ |x| < 1e16, ngoài ra dạng mũ "1e+16".
fn python_float(v: f64) -> String {
    if v == 0.0 || (1e-4..1e16).contains(&v.abs()) {
        let s = v.to_string();
        return if s.contains('.') { s } else { s + ".0" };
    }
    let s = format!("{v:e}");
    match s.split_once('e') {
        Some((mantissa, exp)) => {
            let (sign, digits) = exp.strip_prefix('-').map_or(('+', exp), |d| ('-', d));
            format!("{mantissa}e{sign}{digits:0>2}")
        }
        None => s,
    }
}

const MAX_DEPTH: usize = 64;

struct Parser<'a> {
    text: &'a str,
    at: usize,
    depth: usize,
}

impl Parser<'_> {
    fn error(&self, what: &str) -> String {
        let line = self.text.as_bytes()[..self.at].iter().filter(|&&b| b == b'\n').count() + 1;
        format!("dòng {line}: {what}")
    }

    fn peek(&self) -> Option<u8> {
        self.text.as_bytes().get(self.at).copied()
    }

    fn space(&mut self) -> Result<(), String> {
        loop {
            let rest = &self.text[self.at..];
            if let Some(comment) = rest.strip_prefix("//") {
                self.at += 2 + comment.find('\n').unwrap_or(comment.len());
            } else if let Some(comment) = rest.strip_prefix("/*") {
                self.at += 4 + comment.find("*/").ok_or_else(|| self.error("chú thích chưa đóng"))?;
            } else if rest.starts_with([' ', '\t', '\r', '\n']) {
                self.at += 1;
            } else {
                return Ok(());
            }
        }
    }

    fn eat(&mut self, c: u8) -> bool {
        let hit = self.peek() == Some(c);
        self.at += usize::from(hit);
        hit
    }

    fn value(&mut self) -> Result<Json, String> {
        self.space()?;
        match self.peek() {
            Some(b'{') => self.nested(Self::object),
            Some(b'[') => self.nested(Self::array),
            Some(b'"') => self.string().map(Json::Str),
            Some(b'-' | b'0'..=b'9') => self.number(),
            _ => {
                for (word, value) in [("true", Json::Bool(true)), ("false", Json::Bool(false)), ("null", Json::Null)] {
                    if self.text[self.at..].starts_with(word) {
                        self.at += word.len();
                        return Ok(value);
                    }
                }
                Err(self.error("giá trị không hợp lệ"))
            }
        }
    }

    fn nested(&mut self, read: impl FnOnce(&mut Self) -> Result<Json, String>) -> Result<Json, String> {
        self.depth += 1;
        if self.depth > MAX_DEPTH {
            return Err(self.error("lồng nhau quá sâu"));
        }
        self.at += 1;
        let value = read(self);
        self.depth -= 1;
        value
    }

    fn object(&mut self) -> Result<Json, String> {
        let mut out = Json::Obj(Vec::new());
        loop {
            self.space()?;
            if self.eat(b'}') {
                return Ok(out);
            }
            if self.peek() != Some(b'"') {
                return Err(self.error("thiếu tên khoá"));
            }
            let key = self.string()?;
            self.space()?;
            if !self.eat(b':') {
                return Err(self.error("thiếu dấu hai chấm"));
            }
            let value = self.value()?;
            out.set(&key, value);
            self.space()?;
            if !self.eat(b',') && self.peek() != Some(b'}') {
                return Err(self.error("thiếu dấu phẩy"));
            }
        }
    }

    fn array(&mut self) -> Result<Json, String> {
        let mut out = Vec::new();
        loop {
            self.space()?;
            if self.eat(b']') {
                return Ok(Json::Arr(out));
            }
            out.push(self.value()?);
            self.space()?;
            if !self.eat(b',') && self.peek() != Some(b']') {
                return Err(self.error("thiếu dấu phẩy"));
            }
        }
    }

    fn number(&mut self) -> Result<Json, String> {
        let rest = &self.text[self.at..];
        let raw = &rest[..rest.find(|c: char| !matches!(c, '0'..='9' | '+' | '-' | '.' | 'e' | 'E')).unwrap_or(rest.len())];
        let digits = raw.strip_prefix('-').unwrap_or(raw);
        let ok = raw.parse::<f64>().is_ok() && digits.starts_with(|c: char| c.is_ascii_digit()) && !raw.ends_with('.');
        if !ok || (digits.len() > 1 && digits.starts_with('0') && digits.as_bytes()[1].is_ascii_digit()) {
            return Err(self.error("số không hợp lệ"));
        }
        self.at += raw.len();
        Ok(Json::Num(raw.to_owned()))
    }

    fn string(&mut self) -> Result<String, String> {
        self.at += 1;
        let mut out = String::new();
        loop {
            let rest = &self.text[self.at..];
            let stop = rest.find(['"', '\\']).ok_or_else(|| self.error("chuỗi chưa đóng"))?;
            if rest[..stop].chars().any(|c| c < ' ') {
                return Err(self.error("ký tự điều khiển trong chuỗi"));
            }
            out.push_str(&rest[..stop]);
            self.at += stop + 1;
            if rest.as_bytes()[stop] == b'"' {
                return Ok(out);
            }
            let escape = self.peek().ok_or_else(|| self.error("chuỗi chưa đóng"))?;
            self.at += 1;
            out.push(match escape {
                b'"' | b'\\' | b'/' => char::from(escape),
                b'n' => '\n',
                b'r' => '\r',
                b't' => '\t',
                b'b' => '\u{8}',
                b'f' => '\u{c}',
                b'u' => self.unicode()?,
                _ => return Err(self.error("ký tự thoát không hợp lệ")),
            });
        }
    }

    fn unicode(&mut self) -> Result<char, String> {
        let unit = |p: &mut Self| {
            let hex = p.text.get(p.at..p.at + 4).filter(|h| h.bytes().all(|b| b.is_ascii_hexdigit()));
            let unit = hex.and_then(|h| u16::from_str_radix(h, 16).ok()).ok_or_else(|| p.error("mã \\u không hợp lệ"))?;
            p.at += 4;
            Ok::<_, String>(unit)
        };
        let mut units = vec![unit(self)?];
        if (0xD800..0xDC00).contains(&units[0]) && self.text[self.at..].starts_with("\\u") {
            self.at += 2;
            units.push(unit(self)?);
        }
        String::from_utf16(&units).ok().and_then(|s| s.chars().next()).ok_or_else(|| self.error("cặp \\u không hợp lệ"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn roundtrip(s: &str) -> String {
        Json::parse(s.as_bytes()).expect("đọc được").to_python()
    }

    #[test]
    fn output_matches_python_dumps() {
        // Kết quả lấy từ python: json.dumps(json.loads(...), indent=2, ensure_ascii=False)
        assert_eq!(
            roundtrip(r#"{"b":1,"a":[],"o":{},"x":[1.0,1e16,0.00001,-0.5,1E2,true,null],"s":"\u0001\t\"é\ud83d\ude00\/"}"#),
            "{\n  \"b\": 1,\n  \"a\": [],\n  \"o\": {},\n  \"x\": [\n    1.0,\n    1e+16,\n    1e-05,\n    -0.5,\n    100.0,\n    true,\n    null\n  ],\n  \"s\": \"\\u0001\\t\\\"é😀/\"\n}"
        );
    }

    #[test]
    fn hand_edited_files_are_accepted() {
        assert_eq!(roundtrip("\u{feff}{ // chú thích\n \"a\": 1, /* x */ \"b\": [2,],\n}"), "{\n  \"a\": 1,\n  \"b\": [\n    2\n  ]\n}");
    }

    #[test]
    fn broken_files_name_the_line() {
        for bad in ["", "{", "{\"a\":01}", "[1 2]", "{\"a\" 1}", "\"\\ud800\"", "\"a", "1.", "{} x", "nul"] {
            assert!(Json::parse(bad.as_bytes()).is_err(), "{bad}");
        }
        assert_eq!(Json::parse(b"{\n\"a\":\nx}").expect_err("hỏng"), "dòng 3: giá trị không hợp lệ");
        assert!(Json::parse("[".repeat(100_000).as_bytes()).is_err());
    }

    #[test]
    fn keys_keep_their_place_and_last_duplicate_wins() {
        let mut v = Json::parse(br#"{"a":1,"b":2,"a":3}"#).expect("đọc");
        v.set("b", "x".into());
        v.set("c", 4.into());
        assert_eq!(v, Json::obj([("a", 3.into()), ("b", "x".into()), ("c", 4.into())]));
        assert!(v.remove("a") && !v.remove("a"));
    }
}
