//! `str.casefold()` của Python. Script của bộ công cụ SDK xếp và so tên file bằng hàm này; muốn dự án GP5 trùng
//! từng byte thì phải dùng đúng bảng của Python, không dùng `to_lowercase`.

use std::{collections::HashMap, sync::LazyLock};

static TABLE: LazyLock<HashMap<char, String>> = LazyLock::new(|| {
    include_str!("../../../assets/python_casefold.txt")
        .lines()
        .filter_map(|line| {
            let (from, to) = line.split_once(':')?;
            let code = |s: &str| u32::from_str_radix(s, 16).ok().and_then(char::from_u32);
            Some((code(from)?, to.split(' ').filter_map(code).collect()))
        })
        .collect()
});

/// So hai kết quả bằng `<` của Rust là đúng thứ tự mã ký tự như Python.
#[must_use]
pub(super) fn fold(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for c in s.chars() {
        match TABLE.get(&c) {
            Some(folded) => out.push_str(folded),
            None => out.push(c),
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn follows_python_casefold() {
        assert_eq!(fold("SCE_SYS/Icon0.PNG"), "sce_sys/icon0.png");
        assert_eq!(fold("Straße"), "strasse");
        assert_eq!(fold("ĐẶNG"), "đặng");
        assert_eq!(fold("İ"), "i\u{307}");
    }
}
