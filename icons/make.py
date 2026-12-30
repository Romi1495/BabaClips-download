"""Makes the .ico files, the installer's pictures and the website's icon from cat.jpg. Only needed after changing the photo, a size or a colour.

    pip install pillow
    python icons/make.py
"""
import io
import struct
from pathlib import Path
from PIL import Image, ImageDraw, ImageEnhance

HERE = Path(__file__).parent
PHOTO = Image.open(HERE / "cat.jpg").convert("RGB")
APP_SIZES = 16, 20, 24, 32, 40, 48, 64, 128, 256
TRAY_SIZES = 16, 20, 24, 28, 32, 40, 48  # Windows display scale 100% to 300%

# Brighter than the Nord colours in the clip window, which turn muddy next to brown fur at 16 pixels.
STATES = {"idle": (0x9A, 0xA3, 0xB5), "live": (0x4C, 0xD9, 0x4C), "recording": (0xF0, 0x30, 0x3C)}


def rounded(size, radius):
    big = Image.new("L", (size * 8, size * 8))
    ImageDraw.Draw(big).rounded_rectangle((0, 0, size * 8 - 1, size * 8 - 1), size * 8 * radius, fill=255)
    return big.resize((size, size), Image.BOX)


def cat(size):
    picture = PHOTO.resize((size, size), Image.LANCZOS)
    if size <= 48:  # small pictures of dark fur need the help
        picture = ImageEnhance.Contrast(ImageEnhance.Brightness(picture).enhance(1.12)).enhance(1.12)
    return picture


def app(size):
    icon = cat(size).convert("RGBA")
    icon.putalpha(rounded(size, 0.22))
    return icon


def tray(size, state):
    """The cat in a frame whose colour is the state. While waiting, the cat is grey too."""
    frame = max(2, round(size * 0.12))
    inner = size - 2 * frame
    picture = cat(inner)
    if state == "idle":
        picture = picture.convert("L").convert("RGB")
    icon = Image.new("RGBA", (size, size), STATES[state])
    icon.paste(picture, (frame, frame), rounded(inner, 0.18))
    icon.putalpha(rounded(size, 0.25))
    return icon


def bitmap(image):
    """The older format inside .ico files, which every part of Windows reads at small sizes."""
    size = image.width
    pixels = image.transpose(Image.FLIP_TOP_BOTTOM).tobytes("raw", "BGRA")
    mask = bytes((size + 31) // 32 * 4 * size)  # unused, since the pixels carry their own transparency
    return struct.pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0, len(pixels) + len(mask), 0, 0, 0, 0) + pixels + mask


def png(image):
    out = io.BytesIO()
    image.save(out, "PNG")
    return out.getvalue()


def save(name, images):
    data = [png(i) if i.width > 48 else bitmap(i) for i in images]
    offset = 6 + 16 * len(images)
    header = struct.pack("<HHH", 0, 1, len(images))
    for image, d in zip(images, data):
        header += struct.pack("<BBBBHHII", image.width % 256, image.width % 256, 0, 0, 1, 32, len(d), offset)
        offset += len(d)
    (HERE / name).write_bytes(header + b"".join(data))


save("app.ico", [app(s) for s in APP_SIZES])
for state in STATES:
    save(f"tray-{state}.ico", [tray(s, state) for s in TRAY_SIZES])
# The installer: in the corner, and beside the text on its last page.
app(256).save(HERE / "setup.png")
PHOTO.resize((772, 772), Image.LANCZOS).crop((190, 0, 593, 772)).save(HERE / "setup-side.png")
# The website shows it 16 to 28 pixels wide, so this is enough for sharp phone screens.
app(96).save(HERE.parent / "cloud" / "site" / "icon.png", optimize=True)
