//! Danh sách trang và cách chúng xếp trong thanh bên.

use crate::{badge::Platform, kit::glyph};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Route {
    Ps4Package,
    Ps4Game,
    Ps4Update,
    Ps4Dlc,
    Ps4Merge,
    Ps5Package,
    Ps5Build,
    Ps5Queue,
    ZstdPack,
    ZstdUnpack,
    ZstdQueue,
    Install,
    Ftp,
    Games,
    Save,
    Queue,
}

pub struct Info {
    pub route: Route,
    pub group: &'static str,
    /// Tên ngắn trong thanh bên.
    pub name: &'static str,
    pub title: &'static str,
    pub about: &'static str,
    pub icon: &'static str,
}

const PS4: &str = "PS4 PKG";
const PS5: &str = "PS5 PKG";
const ZSTD: &str = "ZSTD PS5";
const LINK: &str = "KẾT NỐI PS5 · SAVE";
const WORK: &str = "CÔNG VIỆC";

const fn page(route: Route, group: &'static str, icon: &'static str, name: &'static str, title: &'static str, about: &'static str) -> Info {
    Info { route, group, name, title, about, icon }
}

pub const PAGES: [Info; 16] = [
    page(Route::Ps4Package, PS4, glyph::DOWNLOAD, "Xả PKG", "Xả PKG", "Mở .pkg để xem nội dung, xả toàn bộ hoặc từng tệp, và kiểm tra gói còn nguyên không."),
    page(Route::Ps4Game, PS4, glyph::BOX, "Đóng Base", "Đóng Base", "Đóng thư mục game PS4 thành PKG base, cài thẳng lên máy."),
    page(Route::Ps4Update, PS4, glyph::UPDATE, "Đóng Update", "Đóng Update", "Đóng update từ thư mục đã xả. Base chỉ dùng để tham chiếu, bản đang cài trên máy giữ nguyên."),
    page(Route::Ps4Dlc, PS4, glyph::GIFT, "Đóng DLC", "Đóng DLC", "Đóng lại DLC PS4 đã xả, có dữ liệu hoặc chỉ mở quyền."),
    page(Route::Ps4Merge, PS4, glyph::LINK, "Gộp Base + Update", "Gộp Base + Update", "Gộp base và update PS4 thành một PKG base, cài một lần."),
    page(Route::Ps5Build, PS5, glyph::BOX, "Tạo gói", "Tạo gói PS5", "Từ thư mục game (app0) thành FPKG, đóng bằng SDK Sony."),
    page(Route::Ps5Package, PS5, glyph::DOWNLOAD, "Giải nén gói", "Giải nén gói PS5", "Mở FPKG để xem nội dung, xả toàn bộ hoặc từng tệp, và kiểm tra gói còn nguyên không."),
    page(Route::Ps5Queue, PS5, glyph::LIST, "Hàng chờ", "Hàng chờ PS5", "Xếp nhiều game rồi chạy lần lượt, hoặc 1 đến 4 game cùng lúc. Dùng chung thiết lập với trang Tạo gói."),
    page(Route::ZstdPack, ZSTD, glyph::COMPRESS, "Đóng ZSTD", "Đóng ZSTD", "Nén dữ liệu game để tiết kiệm ổ. Ra một thư mục mới, thư mục gốc giữ nguyên."),
    page(Route::ZstdUnpack, ZSTD, glyph::EXPAND, "Giải ZSTD", "Giải ZSTD", "Trả game về dạng tệp thường, ra một thư mục mới."),
    page(Route::ZstdQueue, ZSTD, glyph::LIST, "Hàng chờ", "Hàng chờ ZSTD", "Đóng hoặc giải ZSTD hàng loạt. Thư mục game nguồn không bị sửa."),
    page(Route::Ftp, LINK, glyph::FOLDER, "FTP PS5", "FTP PS5", "Bên trái là máy tính, bên phải là PS5. Bấm đúp tệp .dat hoặc .pkg để xem và lấy tệp bên trong."),
    page(Route::Save, LINK, glyph::SAVE, "Resign Save", "Resign Save", "Đổi chủ save PS4 và PS5 sang tài khoản khác, chép vào máy qua garlic-savemgr."),
    page(Route::Games, LINK, glyph::GAME, "Gói trên PS5", "FPKG trên PS5", "Các gói đã cài trên máy. Mở gói ngay trên PS5 và lấy tệp cần, không phải tải cả gói."),
    page(Route::Install, LINK, glyph::SEND, "Cài lên PS5", "Cài FPKG lên PS5", "PS5 tự kéo gói từ máy tính này qua mạng, không cần USB."),
    page(Route::Queue, WORK, glyph::CLOCK, "Tất cả việc", "Tất cả việc", "Mọi việc đã bấm chạy, từ tất cả các trang."),
];

impl Route {
    /// Điều đáng biết nhất về trang, hiện trong nhãn góc phải.
    pub(crate) fn tag(self) -> &'static str {
        match self {
            Self::Ps4Package | Self::Ps5Package => "GÓI CHỈ ĐƯỢC ĐỌC",
            Self::Ps4Game | Self::Ps4Update | Self::Ps4Dlc | Self::Ps4Merge => "THƯ MỤC NGUỒN GIỮ NGUYÊN",
            Self::Ps5Build => "SDK SONY · NGUỒN GIỮ NGUYÊN",
            Self::Ps5Queue | Self::ZstdQueue => "HÀNG LOẠT · 1–4 GAME CÙNG LÚC",
            Self::ZstdPack | Self::ZstdUnpack => "RA THƯ MỤC MỚI",
            Self::Install => "QUA MẠNG · KHÔNG CẦN USB",
            Self::Ftp => "TRUYỀN VẪN CHẠY KHI CHUYỂN TRANG",
            Self::Games => "KHÔNG SỬA GÌ TRÊN MÁY",
            Self::Save => "SAVE PS4 VÀ PS5",
            Self::Queue => "TẤT CẢ CÁC TRANG",
        }
    }

    /// Huy hiệu của trang.
    pub(crate) fn platform(self) -> Platform {
        match self {
            Self::Ps4Package | Self::Ps4Game | Self::Ps4Update | Self::Ps4Dlc | Self::Ps4Merge => Platform::Ps4,
            Self::Ftp | Self::Games | Self::Install => Platform::Link,
            Self::Save => Platform::Save,
            _ => Platform::Ps5,
        }
    }

    /// Số thứ tự trong thanh bên, từ 1.
    pub(crate) fn number(self) -> usize {
        PAGES.iter().position(|p| p.route == self).map_or(0, |i| i + 1)
    }

    pub(crate) fn info(self) -> &'static Info {
        PAGES.iter().find(|p| p.route == self).unwrap_or(&PAGES[0])
    }

    pub fn all() -> impl Iterator<Item = Self> {
        PAGES.iter().map(|p| p.route)
    }

    #[must_use]
    pub fn title(self) -> &'static str {
        self.info().title
    }

    /// Tên ghi trong tệp cấu hình.
    pub(crate) fn key(self) -> String {
        format!("{self:?}")
    }

    pub(crate) fn from_key(key: &str) -> Option<Self> {
        PAGES.iter().map(|p| p.route).find(|r| r.key() == key)
    }
}

/// Bỏ dấu, chữ thường: để gõ "hang cho" vẫn ra "Hàng chờ".
pub fn plain(text: &str) -> String {
    const MARKS: [(&str, char); 7] =
        [("àáảãạăằắẳẵặâầấẩẫậ", 'a'), ("èéẻẽẹêềếểễệ", 'e'), ("ìíỉĩị", 'i'), ("òóỏõọôồốổỗộơờớởỡợ", 'o'), ("ùúủũụưừứửữự", 'u'), ("ỳýỷỹỵ", 'y'), ("đ", 'd')];
    text.to_lowercase().chars().map(|c| MARKS.iter().find(|(set, _)| set.contains(c)).map_or(c, |(_, base)| *base)).collect()
}

impl Info {
    pub fn matches(&self, needle: &str) -> bool {
        let text = plain(&format!("{} {} {}", self.group, self.name, self.title));
        plain(needle).split_whitespace().all(|word| text.contains(word))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tools_are_found_without_accents() {
        let found = |needle: &str| PAGES.iter().filter(|p| p.matches(needle)).map(|p| p.route).collect::<Vec<_>>();
        assert_eq!(found("hang cho zstd"), [Route::ZstdQueue]);
        assert_eq!(found("GỘP"), [Route::Ps4Merge]);
        assert_eq!(found("khong co"), []);
    }
}
