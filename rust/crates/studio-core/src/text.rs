//! Định dạng số và so sánh chuỗi giống bản C#.

use std::cmp::Ordering;

#[must_use]
#[expect(clippy::cast_precision_loss, reason = "chỉ để hiện dung lượng")]
pub fn format_size(bytes: u64) -> String {
    match bytes {
        0x4000_0000.. => format!("{:.2} GB", bytes as f64 / (1u64 << 30) as f64),
        0x10_0000.. => format!("{:.1} MB", bytes as f64 / (1u64 << 20) as f64),
        0x400.. => format!("{:.1} KB", bytes as f64 / 1024.0),
        _ => format!("{bytes} B"),
    }
}

/// Số có dấu chấm ngăn hàng nghìn: 1.234.567.
#[must_use]
pub fn group_digits(n: u64) -> String {
    let digits = n.to_string();
    let mut out = String::with_capacity(digits.len() + digits.len() / 3);
    for (i, c) in digits.chars().enumerate() {
        if i > 0 && (digits.len() - i).is_multiple_of(3) {
            out.push('.');
        }
        out.push(c);
    }
    out
}

#[must_use]
pub fn hex_upper(bytes: &[u8]) -> String {
    use std::fmt::Write as _;
    bytes.iter().fold(String::with_capacity(bytes.len() * 2), |mut s, b| {
        // Ghi vào String không bao giờ lỗi.
        let _ = write!(s, "{b:02X}");
        s
    })
}

#[must_use]
pub fn hex_lower(bytes: &[u8]) -> String {
    hex_upper(bytes).to_ascii_lowercase()
}

/// Thứ tự `string.CompareOrdinal` của .NET (theo đơn vị UTF-16, khác UTF-8 ở ký tự ngoài BMP).
#[must_use]
pub fn cmp_ordinal(a: &str, b: &str) -> Ordering {
    a.encode_utf16().cmp(b.encode_utf16())
}

/// Khoá so tên file không phân biệt hoa thường như Windows (`StringComparer.OrdinalIgnoreCase`).
#[must_use]
pub fn fold_case(s: &str) -> String {
    s.chars()
        .map(|c| {
            let mut upper = c.to_uppercase();
            match (upper.next(), upper.next()) {
                (Some(u), None) => u,
                _ => c, // 'ß' → "SS": Windows giữ nguyên
            }
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sizes_use_binary_units() {
        assert_eq!(format_size(1023), "1023 B");
        assert_eq!(format_size(1536), "1.5 KB");
        assert_eq!(format_size(5 << 30), "5.00 GB");
    }

    #[test]
    fn digits_are_grouped_by_three() {
        assert_eq!(group_digits(0), "0");
        assert_eq!(group_digits(999), "999");
        assert_eq!(group_digits(1_234_567), "1.234.567");
    }

    #[test]
    fn ordinal_order_follows_utf16_not_utf8() {
        // U+1F600 mã hoá UTF-16 bắt đầu bằng D83D, nhỏ hơn U+FF21, trong khi UTF-8 thì ngược lại.
        assert_eq!(cmp_ordinal("\u{1F600}", "\u{FF21}"), Ordering::Less);
        assert_eq!("\u{1F600}".cmp("\u{FF21}"), Ordering::Greater);
    }

    #[test]
    fn fold_case_handles_vietnamese() {
        assert_eq!(fold_case("Việt Hoá.TXT"), fold_case("VIỆT HOÁ.txt"));
        assert_eq!(fold_case("ß"), "ß");
    }
}
