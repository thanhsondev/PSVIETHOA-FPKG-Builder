#!/usr/bin/env python3
"""Tạo hình nền và cách bày cửa sổ của bộ cài .dmg: installer/macos/background.tiff, background-signed.tiff và DS_Store.

background-signed.tiff dành cho bản ký bằng Developer ID: macOS không chặn lần mở đầu nữa nên bỏ phần chỉ dẫn đó.

Chỉ chạy lại khi muốn đổi hình hay vị trí; scripts/publish-macos.sh dùng hai tệp đã tạo sẵn nên máy đóng gói không cần thư viện nào thêm.
Cần: pip install pillow ds_store mac_alias  (và tiffutil của macOS).

Vì sao không nhờ Finder bày hộ như các công cụ khác: cách đó mở cửa sổ và hỏi quyền điều khiển Finder trên máy đóng gói. Vì sao hình nền sáng: có hình nền thì Finder luôn vẽ tên tệp bằng chữ đen,
kể cả khi máy dùng giao diện tối.
"""
from __future__ import annotations

import datetime
import subprocess
import tempfile
from pathlib import Path

from ds_store import DSStore
from mac_alias import Alias
from mac_alias.alias import ALIAS_EJECTABLE_DISK, ALIAS_KIND_FILE, ALIAS_NO_CNID, TargetInfo, VolumeInfo
from PIL import Image, ImageDraw, ImageFilter, ImageFont

HERE = Path(__file__).resolve().parent
VOLUME = "PSVIETHOA FPKG Builder"  # tên ổ khi mở .dmg; đổi thì phải tạo lại DS_Store, vì đường dẫn tới hình nền có tên ổ
APP = VOLUME + ".app"
WIDTH, HEIGHT = 640, 420  # cả thanh tiêu đề của cửa sổ; hình nền cao bằng chừng đó nên không bao giờ hở mép trắng
ICON = 112
APP_AT, APPLICATIONS_AT = (180, 158), (460, 158)  # tâm của icon, tính từ góc trên bên trái của phần nội dung

GROUND, CARD, INK, INK2, TINT = (242, 241, 239), (255, 255, 255), (0, 0, 0, 224), (0, 0, 0, 140), (43, 35, 212)


def font(size: float, weight: int) -> ImageFont.FreeTypeFont:
    face = ImageFont.truetype("/System/Library/Fonts/SFNS.ttf", size)
    axes = face.get_variation_axes()
    values = []
    for axis in axes:
        name = axis["name"].decode() if isinstance(axis["name"], bytes) else axis["name"]
        values.append(weight if name == "Weight" else max(axis["minimum"], min(axis["maximum"], size / SCALE)) if name == "Optical Size" else axis["default"])
    face.set_variation_by_axes(values)
    return face


SCALE = 1


def draw(scale: int, signed: bool) -> Image.Image:
    global SCALE
    SCALE = scale
    s = lambda v: round(v * scale)  # noqa: E731
    picture = Image.new("RGBA", (s(WIDTH), s(HEIGHT)), GROUND + (255,))

    # Viên thuốc trắng dưới cùng, như thanh nổi trong ứng dụng, bóng rất nhẹ. Icon thì đặt thẳng lên nền: icon của ứng dụng màu trắng, nằm trên thẻ trắng sẽ chìm mất.
    middle_x, pill = WIDTH / 2, (112, 306, WIDTH - 112, 346)
    big = Image.new("L", (picture.width * 4, picture.height * 4), 0)
    ImageDraw.Draw(big).rounded_rectangle([round(v * scale * 4) for v in pill], radius=round(20 * scale * 4), fill=255)
    capsule = big.resize(picture.size, Image.LANCZOS)
    shadow = Image.new("RGBA", picture.size, (0, 0, 0, 0))
    shadow.paste((0, 0, 0, 34), (0, s(5)), capsule)
    if not signed:
        picture.alpha_composite(shadow.filter(ImageFilter.GaussianBlur(s(10))))
        picture.paste(Image.new("RGBA", picture.size, CARD + (255,)), (0, 0), capsule)

    # Mũi tên: nét tròn đầu, vẽ lớn gấp bốn rồi thu lại cho mịn
    arrow = Image.new("L", big.size, 0)
    pen = ImageDraw.Draw(arrow)
    f = lambda v: v * scale * 4  # noqa: E731
    middle, thick = (APP_AT[0] + APPLICATIONS_AT[0]) / 2, 5
    left, right, y = middle - 34, middle + 34, APP_AT[1]
    for a, b in (((left, y), (right, y)), ((right - 15, y - 15), (right, y)), ((right - 15, y + 15), (right, y))):
        pen.line((f(a[0]), f(a[1]), f(b[0]), f(b[1])), fill=255, width=round(f(thick)))
        for x, z in (a, b):
            pen.ellipse((f(x - thick / 2), f(z - thick / 2), f(x + thick / 2), f(z + thick / 2)), fill=255)
    picture.paste(Image.new("RGBA", picture.size, TINT + (255,)), (0, 0), arrow.resize(picture.size, Image.LANCZOS))

    words = Image.new("RGBA", picture.size, (0, 0, 0, 0))
    text = ImageDraw.Draw(words)

    def line(y: float, parts: list[tuple[str, float, int, tuple, float]]) -> None:
        """Một dòng canh giữa, từng mẩu (chữ, cỡ, độ đậm, màu, khoảng cách chữ tính theo cỡ): tệp phông không mang khoảng cách mà CoreText tự thêm, nên phải tự đặt từng chữ."""
        faces = [(font(s(size), weight), size, track) for _, size, weight, _, track in parts]
        widths = [sum(face.getlength(c) + track * size * scale for c in t) for (t, *_), (face, size, track) in zip(parts, faces)]
        x = middle_x * scale - sum(widths) / 2
        for (t, _, _, color, _), (face, size, track) in zip(parts, faces):
            for c in t:
                text.text((x, y * scale), c, font=face, fill=color, anchor="ls")
                x += face.getlength(c) + track * size * scale

    line(50, [("Drag the app into the Applications folder", 20, 700, INK, -0.028)])
    if signed:
        picture.alpha_composite(words)
        return picture.convert("RGB")

    line(292, [("The first time you open it, macOS asks for your permission", 12, 450, INK2, -0.024)])
    step, gap = (12.5, 640, INK, -0.026), (12.5, 450, INK2, 0)
    line(330.5, [("System Settings", *step), ("   ›   ", *gap), ("Privacy & Security", *step), ("   ›   ", *gap), ("Open Anyway", *step)])
    picture.alpha_composite(words)
    return picture.convert("RGB")


def main() -> None:
    with tempfile.TemporaryDirectory() as folder:
        for name, signed in (("background.tiff", False), ("background-signed.tiff", True)):
            one, two = Path(folder, "1x.png"), Path(folder, "2x.png")
            draw(1, signed).save(one, dpi=(72, 72))
            draw(2, signed).save(two, dpi=(144, 144))
            subprocess.run(["tiffutil", "-cathidpicheck", str(one), str(two), "-out", str(HERE / name)], check=True, capture_output=True)

    # Lối tới hình nền ghi bằng tên ổ và đường dẫn, không ghi số hiệu tệp: mỗi bản .dmg có số khác, và số của APFS còn dài hơn chỗ dành cho nó.
    made = datetime.datetime(2026, 1, 1, tzinfo=datetime.timezone.utc)
    alias = Alias(
        volume=VolumeInfo(VOLUME, made, b"H+", ALIAS_EJECTABLE_DISK, 0, b"\0\0", posix_path="/Volumes/" + VOLUME),
        target=TargetInfo(ALIAS_KIND_FILE, "background.tiff", ALIAS_NO_CNID, ALIAS_NO_CNID, made, b"\0\0\0\0", b"\0\0\0\0",
                          folder_name=".background", carbon_path=f"{VOLUME}:.background:background.tiff", posix_path="/.background/background.tiff"))

    store = HERE / "DS_Store"
    store.unlink(missing_ok=True)
    with DSStore.open(str(store), "w+") as d:
        d["."]["bwsp"] = {
            "WindowBounds": f"{{{{200, 160}}, {{{WIDTH}, {HEIGHT}}}}}", "ContainerShowSidebar": False, "ShowSidebar": False, "ShowStatusBar": False, "ShowPathbar": False, "ShowTabView": False,
            "ShowToolbar": False, "SidebarWidth": 0, "PreviewPaneVisibility": False,
        }
        # Thiếu ba màu nền thì Finder bỏ qua cả khối này, dù nền là hình.
        d["."]["icvp"] = {
            "viewOptionsVersion": 1, "arrangeBy": "none", "iconSize": float(ICON), "textSize": 13.0, "labelOnBottom": True, "showItemInfo": False, "showIconPreview": True,
            "gridSpacing": 100.0, "gridOffsetX": 0.0, "gridOffsetY": 0.0, "scrollPositionX": 0.0, "scrollPositionY": 0.0,
            "backgroundType": 2, "backgroundImageAlias": alias.to_bytes(), "backgroundColorRed": 1.0, "backgroundColorGreen": 1.0, "backgroundColorBlue": 1.0,
        }
        d["."]["vSrn"] = ("long", 1)
        d["."]["icvl"] = ("type", b"icnv")
        d[APP]["Iloc"] = APP_AT
        d["Applications"]["Iloc"] = APPLICATIONS_AT
        # Ai bật xem tệp ẩn thì các tệp này nằm ngoài cửa sổ, không đè lên hình
        for index, name in enumerate((".background", ".DS_Store", ".VolumeIcon.icns", ".fseventsd", ".Trashes")):
            d[name]["Iloc"] = (90 + index * 120, 620)

    print(f"background.tiff: {(HERE / 'background.tiff').stat().st_size:,} byte, DS_Store: {store.stat().st_size:,} byte")


if __name__ == "__main__":
    main()
