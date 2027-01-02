//! Màu, phông chữ và dáng chung.

use std::{
    fs,
    path::PathBuf,
    sync::{Arc, LazyLock},
};

use eframe::egui::{Color32, Context, CornerRadius, FontData, FontDefinitions, FontFamily, FontId, Margin, Stroke, TextStyle, Theme, Vec2, Visuals, epaint::Shadow};

const fn rgb(hex: u32) -> Color32 {
    let [_, r, g, b] = hex.to_be_bytes();
    Color32::from_rgb(r, g, b)
}

pub const BG: Color32 = rgb(0x0B_1220);
pub const SIDEBAR: Color32 = rgb(0x0F_172A);
pub const PANEL: Color32 = rgb(0x15_1E2E);
/// Thẻ con nằm trong thẻ.
pub const INSET: Color32 = rgb(0x1B_2336);
pub const RAISED: Color32 = rgb(0x1C_2940);
pub const HOVER: Color32 = rgb(0x26_354F);
pub const FIELD: Color32 = rgb(0x0E_1626);
pub const LINE: Color32 = rgb(0x2B_3850);
pub const LINE_SOFT: Color32 = rgb(0x1E_293B);
/// Viền của nút, sáng hơn viền thẻ để nút nổi lên.
pub const LINE_BUTTON: Color32 = rgb(0x38_507A);
pub const INK: Color32 = rgb(0xF8_FAFC);
pub const SOFT_INK: Color32 = rgb(0xC9_D3E3);
pub const MUTED: Color32 = rgb(0x9A_A9BE);
pub const ACCENT: Color32 = rgb(0x22_C55E);
pub const ACCENT_INK: Color32 = rgb(0x06_1A10);
pub const ACCENT_SOFT: Color32 = rgb(0x12_301F);
pub const ACCENT_LINE: Color32 = rgb(0x1F_5135);
pub const OK: Color32 = rgb(0x4A_DE80);
pub const INFO: Color32 = rgb(0x38_BDF8);
pub const WARN: Color32 = rgb(0xFB_BF24);
pub const DANGER: Color32 = rgb(0xF8_7171);

pub const RADIUS: CornerRadius = CornerRadius::same(7);
pub const CARD_RADIUS: CornerRadius = CornerRadius::same(10);

const SEMIBOLD: &str = "semi";
const BOLD: &str = "bold";
const DISPLAY: &str = "display";
const ICONS: &str = "icons";

pub fn text(size: f32) -> FontId {
    FontId::new(size, FontFamily::Proportional)
}

pub fn semi(size: f32) -> FontId {
    FontId::new(size, FontFamily::Name(SEMIBOLD.into()))
}

pub fn bold(size: f32) -> FontId {
    FontId::new(size, FontFamily::Name(BOLD.into()))
}

/// Tiêu đề lớn.
pub fn display(size: f32) -> FontId {
    FontId::new(size, FontFamily::Name(DISPLAY.into()))
}

pub fn mono(size: f32) -> FontId {
    FontId::new(size, FontFamily::Monospace)
}

pub fn icons(size: f32) -> FontId {
    FontId::new(size, FontFamily::Name(ICONS.into()))
}

/// Segoe UI Variable: một tệp chứa mọi độ đậm (`wght`) và cỡ quang học (`opsz`).
const VARIABLE: &str = "SegUIVar.ttf";
/// Giữ một bản cho mọi độ đậm.
static VARIABLE_DATA: LazyLock<Option<Vec<u8>>> = LazyLock::new(|| fs::read(font_dir().join(VARIABLE)).ok());

fn font_dir() -> PathBuf {
    std::env::var_os("WINDIR").map_or_else(|| PathBuf::from(r"C:\Windows"), PathBuf::from).join("Fonts")
}

/// Phông của Windows: có đủ chữ Việt, và người dùng quen mắt. Thiếu tệp nào thì phông kế tiếp thay chỗ.
fn fonts() -> FontDefinitions {
    let mut fonts = FontDefinitions::default();
    let dir = font_dir();
    let rest = fonts.families[&FontFamily::Proportional].clone();
    let read = |file: &str| fs::read(dir.join(file)).ok().map(FontData::from_owned);
    let mut family = |family: FontFamily, shape: Option<(f32, f32)>, files: &[&str]| {
        let mut names = Vec::new();
        if let Some((weight, optical)) = shape
            && let Some(raw) = VARIABLE_DATA.as_deref()
        {
            let mut data = FontData::from_static(raw);
            data.tweak.coords.push(b"wght", weight);
            data.tweak.coords.push(b"opsz", optical);
            let name = format!("{VARIABLE} {weight} {optical}");
            fonts.font_data.insert(name.clone(), Arc::new(data));
            names.push(name);
        }
        for file in files {
            if !fonts.font_data.contains_key(*file)
                && let Some(data) = read(file)
            {
                fonts.font_data.insert((*file).to_owned(), Arc::new(data));
            }
            if fonts.font_data.contains_key(*file) {
                names.push((*file).to_owned());
            }
        }
        names.extend_from_slice(&rest);
        fonts.families.insert(family, names);
    };
    family(FontFamily::Proportional, Some((400.0, 10.5)), &["segoeui.ttf", "seguisym.ttf"]);
    family(FontFamily::Name(SEMIBOLD.into()), Some((600.0, 10.5)), &["seguisb.ttf", "segoeui.ttf"]);
    family(FontFamily::Name(BOLD.into()), Some((700.0, 10.5)), &["segoeuib.ttf", "segoeui.ttf"]);
    family(FontFamily::Name(DISPLAY.into()), Some((600.0, 28.0)), &["seguisb.ttf", "segoeui.ttf"]);
    family(FontFamily::Monospace, None, &["CascadiaMono.ttf", "consola.ttf"]);
    // Windows 10 không có Segoe Fluent Icons; MDL2 dùng cùng mã.
    family(FontFamily::Name(ICONS.into()), None, &["SegoeIcons.ttf", "segmdl2.ttf"]);
    fonts
}

/// Tên game tiếng Nhật, Hàn, Trung: phông của Windows nặng gần 50 MB nên nạp ở luồng khác, sau khi cửa sổ đã hiện.
fn add_wide_fonts(ctx: &Context) {
    let ctx = ctx.clone();
    std::thread::spawn(move || {
        let (mut fonts, dir) = (fonts(), font_dir());
        for file in ["YuGothM.ttc", "malgun.ttf", "msyh.ttc"] {
            let Ok(raw) = fs::read(dir.join(file)) else { continue };
            fonts.font_data.insert(file.to_owned(), Arc::new(FontData::from_owned(raw)));
            let icons = FontFamily::Name(ICONS.into());
            fonts.families.iter_mut().filter(|(family, _)| **family != icons).for_each(|(_, names)| names.push(file.to_owned()));
        }
        ctx.set_fonts(fonts);
        ctx.request_repaint();
    });
}

pub fn apply(ctx: &Context) {
    ctx.set_fonts(fonts());
    add_wide_fonts(ctx);
    ctx.set_theme(Theme::Dark);
    // App tự lo Ctrl +/- vì còn phóng theo cửa sổ.
    ctx.options_mut(|o| o.zoom_with_keyboard = false);
    ctx.all_styles_mut(|style| {
        style.text_styles = [
            (TextStyle::Body, text(13.0)),
            (TextStyle::Button, semi(13.0)),
            (TextStyle::Heading, display(26.0)),
            (TextStyle::Small, text(11.5)),
            (TextStyle::Monospace, mono(12.0)),
        ]
        .into();
        style.spacing.item_spacing = Vec2::new(8.0, 8.0);
        style.spacing.button_padding = Vec2::new(12.0, 7.0);
        style.spacing.interact_size.y = 32.0;
        style.spacing.icon_width = 18.0;
        style.spacing.icon_width_inner = 10.0;
        style.spacing.icon_spacing = 8.0;
        style.spacing.combo_height = 320.0;
        style.spacing.window_margin = Margin::same(20);
        style.spacing.scroll.floating = false;
        style.spacing.scroll.bar_width = 6.0;
        style.spacing.scroll.bar_inner_margin = 8.0;
        style.spacing.scroll.bar_outer_margin = 0.0;
        style.spacing.scroll.foreground_color = false;
        style.visuals = visuals();
    });
}

fn visuals() -> Visuals {
    let mut v = Visuals::dark();
    v.panel_fill = BG;
    v.window_fill = PANEL;
    v.window_stroke = Stroke::new(1.0, LINE);
    v.window_corner_radius = CornerRadius::same(12);
    v.menu_corner_radius = RADIUS;
    v.window_shadow = Shadow { offset: [0, 12], blur: 40, spread: 0, color: Color32::from_black_alpha(140) };
    v.popup_shadow = Shadow { offset: [0, 6], blur: 20, spread: 0, color: Color32::from_black_alpha(120) };
    v.extreme_bg_color = FIELD;
    v.text_edit_bg_color = Some(FIELD);
    v.faint_bg_color = rgb(0x12_1A2A);
    v.hyperlink_color = INFO;
    v.warn_fg_color = WARN;
    v.error_fg_color = DANGER;
    v.weak_text_color = Some(MUTED);
    v.selection.bg_fill = rgb(0x17_4A2E);
    v.selection.stroke = Stroke::new(1.0, INK);
    let states = [
        (&mut v.widgets.noninteractive, PANEL, LINE, INK),
        (&mut v.widgets.inactive, RAISED, LINE_BUTTON, INK),
        (&mut v.widgets.hovered, HOVER, rgb(0x4A_6696), INK),
        (&mut v.widgets.active, HOVER, ACCENT, INK),
        (&mut v.widgets.open, HOVER, LINE, INK),
    ];
    for (w, fill, line, ink) in states {
        (w.bg_fill, w.weak_bg_fill) = (fill, fill);
        w.bg_stroke = Stroke::new(1.0, line);
        w.fg_stroke = Stroke::new(1.0, ink);
        w.corner_radius = RADIUS;
        w.expansion = 0.0;
    }
    v
}
