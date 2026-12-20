"""Generate synthetic drawing fixtures for integration tests.

All drawings and texts are invented for testing. They do not use data from
real documents. Text is rendered with an upright GOST 2.304 font (--font or
SYNTHETIC_DRAWING_FONT) and skewed to the right to imitate GOST italic
lettering; Arial is only a fallback.

Requires: Pillow, numpy, opencv-python.
"""

import argparse
import math
import os

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont


DPI = 200
PAGE_W_MM = 210
PAGE_H_MM = 297
PX_PER_MM = DPI / 25.4
PAGE_W = round(PAGE_W_MM * PX_PER_MM)
PAGE_H = round(PAGE_H_MM * PX_PER_MM)

ITALIC_SKEW_DEG = 12.0
INK = (20, 20, 20)

FONT_PATH = None


def mm(value):
    return int(round(value * PX_PER_MM))


def font(size_mm):
    px = max(8, int(round(size_mm * PX_PER_MM)))
    return ImageFont.truetype(FONT_PATH, px)


def line(draw, x1, y1, x2, y2, width_mm=0.35):
    draw.line(
        [(mm(x1), mm(y1)), (mm(x2), mm(y2))],
        fill=INK,
        width=max(1, int(round(width_mm * PX_PER_MM))),
    )


def rect(draw, x1, y1, x2, y2, width_mm=0.35):
    draw.rectangle(
        [mm(x1), mm(y1), mm(x2), mm(y2)],
        outline=INK,
        width=max(1, int(round(width_mm * PX_PER_MM))),
    )


def render_text_layer(text, size_mm, max_w_mm=None):
    """Render upright text and apply synthetic italic skew to the right."""
    size = size_mm

    while True:
        text_font = font(size)
        probe = Image.new("L", (1, 1))
        bbox = ImageDraw.Draw(probe).textbbox((0, 0), text, font=text_font, anchor="lt")
        width_px = max(1, bbox[2] - bbox[0])
        height_px = max(1, bbox[3] - bbox[1])
        pad = max(2, int(round(0.15 * height_px)))

        if max_w_mm is None or width_px <= mm(max_w_mm) or size <= 0.6:
            break

        size = size * mm(max_w_mm) / float(width_px)
        if size < 0.6:
            size = 0.6

    layer = Image.new("RGBA", (width_px + pad * 2, height_px + pad * 2), (0, 0, 0, 0))
    ImageDraw.Draw(layer).text(
        (pad - bbox[0], pad - bbox[1]),
        text,
        font=text_font,
        fill=INK + (255,),
        anchor="lt",
    )

    skew = math.tan(math.radians(ITALIC_SKEW_DEG))
    skewed_width = layer.width + int(math.ceil(layer.height * skew))
    skewed = layer.transform(
        (skewed_width, layer.height),
        Image.Transform.AFFINE,
        (1, skew, 0, 0, 1, 0),
        Image.Resampling.BICUBIC,
        fillcolor=(0, 0, 0, 0),
    )

    content = skewed.getbbox()
    return skewed.crop(content) if content else skewed


def paste_center(image, cx_mm, cy_mm, text, size_mm, max_w_mm=None):
    layer = render_text_layer(text, size_mm, max_w_mm)
    x = mm(cx_mm) - layer.width // 2
    y = mm(cy_mm) - layer.height // 2
    image.paste(layer, (x, y), layer)


def paste_left(image, x_mm, y_mm, text, size_mm):
    layer = render_text_layer(text, size_mm)
    image.paste(layer, (mm(x_mm), mm(y_mm) - layer.height // 2), layer)


def paste_rotated(image, cx_mm, cy_mm, text, size_mm, max_w_mm=None, angle=90):
    layer = render_text_layer(text, size_mm, max_w_mm)
    layer = layer.rotate(angle, expand=True)
    image.paste(
        layer,
        (mm(cx_mm) - layer.width // 2, mm(cy_mm) - layer.height // 2),
        layer,
    )


def paste_vertical(image, cx_mm, cy_mm, text, size_mm, max_len_mm=None):
    paste_rotated(image, cx_mm, cy_mm, text, size_mm, max_len_mm, angle=90)


def draw_drawing(image, draw):
    # GOST frame: left margin 20 mm, other margins 5 mm.
    rect(draw, 20, 5, 205, 292, width_mm=0.5)

    # Simple plate view with two holes and dimensions.
    rect(draw, 62, 54, 148, 126, width_mm=0.5)
    rect(draw, 70, 62, 140, 118, width_mm=0.35)
    for cx in (88, 122):
        cy = 90
        r = 5.5
        draw.ellipse(
            [mm(cx - r), mm(cy - r), mm(cx + r), mm(cy + r)],
            outline=INK,
            width=max(1, int(round(0.35 * PX_PER_MM))),
        )
        line(draw, cx - 8, cy, cx + 8, cy, 0.18)
        line(draw, cx, cy - 8, cx, cy + 8, 0.18)

    line(draw, 58, 90, 152, 90, 0.18)
    line(draw, 105, 50, 105, 130, 0.18)

    line(draw, 62, 140, 148, 140, 0.18)
    line(draw, 62, 126, 62, 144, 0.18)
    line(draw, 148, 126, 148, 144, 0.18)
    paste_center(image, 105, 146, "86", 3.6)

    line(draw, 160, 54, 160, 126, 0.18)
    line(draw, 148, 54, 164, 54, 0.18)
    line(draw, 148, 126, 164, 126, 0.18)
    paste_center(image, 168, 90, "72", 3.6)

    line(draw, 126, 86, 156, 66, 0.18)
    paste_left(image, 157, 65, "2 отв. Ø11", 3.6)
    paste_center(image, 105, 36, "Корпус", 6.0)


def draw_general_roughness(image, draw):
    # General roughness mark in the top-right corner of the drawing field.
    line(draw, 159.0, 17.2, 162.1, 22.5, 0.4)
    line(draw, 162.1, 22.5, 168.2, 12.0, 0.4)
    line(draw, 168.2, 12.0, 198.0, 12.0, 0.35)
    paste_center(image, 177.0, 19.2, "Ra 3,2", 4.2, max_w_mm=26)


def draw_additional_title_block_graph(image, draw):
    # Top-left extra graph: designation rotated 180 degrees, empty notice
    # number cell and a two-row block to the right (GOST 2.104 first sheet).
    rect(draw, 20, 5, 157, 19, width_mm=0.5)
    line(draw, 90, 5, 90, 19, 0.35)
    line(draw, 104, 5, 104, 19, 0.35)
    line(draw, 104, 12, 157, 12, 0.35)
    paste_rotated(image, 55, 12, "АБВГ.123456.001", 5.4, max_w_mm=64, angle=180)


def draw_additional_graphs_left(image, draw):
    # Two separate tables of additional columns along the left sheet margin.
    x0, x_mid, x2 = 8.0, 13.0, 20.0
    top_block = [5.0, 65.0, 125.0]
    bottom_block = [147.0, 182.0, 207.0, 232.0, 267.0, 292.0]

    for y_start, y_end in ((top_block[0], top_block[-1]), (bottom_block[0], bottom_block[-1])):
        rect(draw, x0, y_start, x2, y_end, width_mm=0.4)
        line(draw, x_mid, y_start, x_mid, y_end, 0.3)

    for y in top_block[1:-1]:
        line(draw, x0, y, x2, y, 0.4)
    for y in bottom_block[1:-1]:
        line(draw, x0, y, x2, y, 0.4)

    # Bottom-up labels per the standard; rendered top-to-bottom here.
    top_rows = [
        ("Перв. примен.", "АБВГ.123456.001"),
        ("Справ. №", ""),
    ]
    bottom_rows = [
        ("Подп. и дата", ""),
        ("Инв. № дубл.", ""),
        ("Взам. инв. №", ""),
        ("Подп. и дата", ""),
        ("Инв. № подл.", ""),
    ]

    left_cx = (x0 + x_mid) / 2.0
    right_cx = (x_mid + x2) / 2.0

    for index, (label, value) in enumerate(top_rows):
        y_start = top_block[index]
        y_end = top_block[index + 1]
        cy = (y_start + y_end) / 2.0
        paste_vertical(image, left_cx, cy, label, 2.9, y_end - y_start - 4.0)
        if value:
            paste_vertical(image, right_cx, cy, value, 3.2, y_end - y_start - 4.0)

    for index, (label, value) in enumerate(bottom_rows):
        y_start = bottom_block[index]
        y_end = bottom_block[index + 1]
        cy = (y_start + y_end) / 2.0
        paste_vertical(image, left_cx, cy, label, 2.9, y_end - y_start - 4.0)
        if value:
            paste_vertical(image, right_cx, cy, value, 2.9, y_end - y_start - 4.0)


def draw_technical_requirements(image):
    lines = [
        "1. Общие допуски по ГОСТ 30893.1-2002: H12, h12, IT14/2.",
        "2. Покрытие Хим.Окс.прм.",
        "3. Острые кромки притупить фаской 0,2 мм под углом 45°.",
        "4. Маркировать Ч и клеймить К на бирке.",
        "5. Остальные ТТ по ОСТ 92-0594-2006.",
    ]
    y = 166.0
    for text in lines:
        paste_left(image, 23, y, text, 4.4)
        y += 12.5


def draw_title_block(image, draw):
    tx, ty = 20.0, 237.0
    rect(draw, tx, ty, tx + 185, ty + 55, width_mm=0.5)

    def local_line(x1, y1, x2, y2, width=0.3):
        line(draw, tx + x1, ty + y1, tx + x2, ty + y2, width)

    # Left part: top 4 rows (7, 10, 23, 15, 10), bottom 7 rows (17, 23, 15, 10).
    for x in (7, 17, 40, 55, 65):
        local_line(x, 0, x, 20)
    for x in (17, 40, 55, 65):
        local_line(x, 20, x, 55)
    for y in (5, 10, 15, 20, 25, 30, 35, 40, 45, 50):
        local_line(0, y, 65, y)

    # Right part.
    local_line(65, 0, 65, 55)
    local_line(65, 15, 185, 15)
    local_line(65, 40, 185, 40)
    local_line(135, 20, 185, 20)
    local_line(135, 35, 185, 35)
    local_line(135, 15, 135, 55)
    local_line(140, 20, 140, 35)
    local_line(145, 20, 145, 35)
    local_line(150, 15, 150, 35)
    local_line(167, 15, 167, 35)
    local_line(155, 35, 155, 40)

    paste_center(image, tx + 125, ty + 7.5, "АБВГ.123456.001", 5.2, max_w_mm=115)
    paste_center(image, tx + 100, ty + 26.5, "Корпус", 7.5, max_w_mm=65)
    paste_center(image, tx + 100, ty + 47.5, "Сталь 45 ГОСТ 1050-2013", 4.0, max_w_mm=66)
    paste_center(image, tx + 142.5, ty + 17.5, "Лит.", 2.5)
    paste_center(image, tx + 158.5, ty + 17.5, "Масса", 2.5, max_w_mm=15)
    paste_center(image, tx + 176, ty + 17.5, "Масштаб", 2.5, max_w_mm=16)
    paste_center(image, tx + 137.5, ty + 27.5, "О", 4.0)
    paste_center(image, tx + 158.5, ty + 27.5, "1,25", 4.6)
    paste_center(image, tx + 176, ty + 27.5, "1:2", 4.6)
    paste_center(image, tx + 145, ty + 37.5, "1", 4.0)
    paste_center(image, tx + 167.5, ty + 37.5, "1", 4.0)
    paste_center(image, tx + 160, ty + 47.5, "ООО Пример", 4.2, max_w_mm=48)

    sign_rows = [
        ("Разраб.", "Петров", "01.02.2025"),
        ("Пров.", "Иванов", "02.02.2025"),
        ("Т. контр.", "Сидоров", "03.02.2025"),
        ("Н. контр.", "Смирнов", "04.02.2025"),
        ("Утв.", "Волков", "05.02.2025"),
    ]
    for index, (role, name, date) in enumerate(sign_rows):
        cy = 27.5 + index * 5
        paste_center(image, tx + 8.5, ty + cy, role, 2.8, max_w_mm=16)
        paste_center(image, tx + 28.5, ty + cy, name, 3.4, max_w_mm=22)
        paste_center(image, tx + 60, ty + cy, date, 2.2, max_w_mm=9.5)

    headers = [
        ("Изм.", 3.5, 7),
        ("Лист", 12, 10),
        ("№ докум.", 28.5, 23),
        ("Подп.", 47.5, 15),
        ("Дата", 60, 10),
    ]
    for label, cx, width in headers:
        paste_center(image, tx + cx, ty + 22.5, label, 2.4, max_w_mm=max(3, width - 1))


def render_ideal():
    image = Image.new("RGB", (PAGE_W, PAGE_H), (255, 255, 255))
    draw = ImageDraw.Draw(image)
    draw_drawing(image, draw)
    draw_general_roughness(image, draw)
    draw_additional_title_block_graph(image, draw)
    draw_additional_graphs_left(image, draw)
    draw_technical_requirements(image)
    draw_title_block(image, draw)
    return image


def save_variants(image, output_dir):
    ideal_path = os.path.join(output_dir, "ideal.png")
    image.save(ideal_path)

    bgr = cv2.cvtColor(np.array(image), cv2.COLOR_RGB2BGR)
    height, width = bgr.shape[:2]
    canvas_w, canvas_h = 1900, 2650
    source = np.float32([[0, 0], [width - 1, 0], [width - 1, height - 1], [0, height - 1]])
    destination = np.float32([[250, 190], [1820, 90], [1860, 2490], [180, 2430]])
    matrix = cv2.getPerspectiveTransform(source, destination)
    perspective = cv2.warpPerspective(
        bgr,
        matrix,
        (canvas_w, canvas_h),
        flags=cv2.INTER_LINEAR,
        borderMode=cv2.BORDER_CONSTANT,
        borderValue=(255, 255, 255),
    )
    cv2.imwrite(os.path.join(output_dir, "perspective.png"), perspective)

    rotated = image.rotate(-90, expand=True)
    rotated.save(os.path.join(output_dir, "rotated90.png"))

    image.save(
        os.path.join(output_dir, "ideal.pdf"),
        "PDF",
        resolution=float(DPI),
        quality=95,
        subsampling=0,
    )


def main():
    global FONT_PATH

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--output-dir",
        default=os.path.join(os.path.dirname(__file__), "..", "src", "DocumentRecognition.IntegrationTests", "Fixtures"),
        help="Directory where the generated fixtures are written.",
    )
    parser.add_argument(
        "--font",
        default=os.environ.get("SYNTHETIC_DRAWING_FONT", r"C:\Windows\Fonts\arial.ttf"),
        help="Path to an upright TrueType/OpenType font (GOST 2.304 type A recommended).",
    )
    args = parser.parse_args()

    FONT_PATH = os.path.abspath(args.font)
    if not os.path.isfile(FONT_PATH):
        raise SystemExit(f"Font not found: {FONT_PATH}")

    output_dir = os.path.abspath(args.output_dir)
    os.makedirs(output_dir, exist_ok=True)

    image = render_ideal()
    save_variants(image, output_dir)

    for name in ("ideal.png", "perspective.png", "rotated90.png", "ideal.pdf"):
        path = os.path.join(output_dir, name)
        print(f"{name}: {os.path.getsize(path)} bytes")


if __name__ == "__main__":
    main()
