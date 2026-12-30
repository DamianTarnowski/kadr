"""Builds the comparison corpus from a folder of lossless photos (for example the Kodak set). Usage: make_corpus.py SOURCE TARGET. Needs Pillow.
CMYK profiles put into TARGET/icc beforehand get a chart and a photo each, with the answers of Little CMS."""
import io
import pathlib
import sys
from concurrent.futures import ThreadPoolExecutor

from PIL import Image, ImageCms

source, target = map(pathlib.Path, sys.argv[1:3])
for folder in ("jpeg", "bmp", "gif", "webp"):
    (target / folder).mkdir(parents=True, exist_ok=True)

srgb = ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes()


def make(number, path):
    photo = Image.open(path).convert("RGB")
    # Odd sizes find mistakes at the edges.
    photo = photo.crop((0, 0, photo.width - number % 17, photo.height - number % 13))
    jpeg = target / "jpeg" / path.stem
    for name, options in {
        "444": dict(quality=92, subsampling=0),
        "422": dict(quality=85, subsampling=1),
        "420": dict(quality=80, subsampling=2),
        "420-progressive": dict(quality=80, subsampling=2, progressive=True),
        "444-progressive": dict(quality=95, subsampling=0, progressive=True, optimize=True),
        "420-restart": dict(quality=75, subsampling=2, restart_marker_blocks=5),
        "progressive-restart": dict(quality=70, subsampling=2, progressive=True, restart_marker_rows=1),
        "profile": dict(quality=85, icc_profile=srgb),
        "low": dict(quality=8, subsampling=2),
    }.items():
        photo.save(f"{jpeg}-{name}.jpg", **options)
    photo.convert("L").save(f"{jpeg}-grey.jpg", quality=85)
    photo.convert("L").save(f"{jpeg}-grey-progressive.jpg", quality=85, progressive=True)
    photo.convert("CMYK").save(f"{jpeg}-cmyk.jpg", quality=90)
    webp = target / "webp" / path.stem
    ramp = Image.linear_gradient("L").resize(photo.size)
    clear = photo.copy()
    clear.putalpha(ramp)
    for name, picture, options in (
        ("low", photo, dict(quality=5, method=number % 7)),
        ("medium", photo, dict(quality=60, method=number % 7)),
        ("high", photo, dict(quality=96, method=number % 7)),
        ("alpha", clear, dict(quality=70, alpha_quality=100)),
        ("alpha-low", clear, dict(quality=30, alpha_quality=20)),
        ("lossless", photo.crop((0, 0, 301 + number, 203 + number)), dict(lossless=True, quality=number * 4, method=number % 7)),
        ("lossless-alpha", clear.crop((9, 90, 201 + number, 203 + number)), dict(lossless=True, exact=True, quality=100, method=6)),
        ("palette", photo.crop((0, 0, 200, 100)).quantize(2 + number * number // 3).convert("RGB"), dict(lossless=True, method=4)),
        ("animation", photo.crop((0, 0, 160, 120)), dict(quality=50, save_all=True, append_images=[photo.crop((40, 40, 200, 160))])),
    ):
        picture.save(f"{webp}-{name}.webp", **options)
    if number < 6:
        small = photo.crop((40, 40, 40 + 101 + number, 40 + 67 + number))
        small.save(target / "bmp" / f"{path.stem}-24.bmp")
        small.convert("RGBA").save(target / "bmp" / f"{path.stem}-32.bmp")
        small.quantize(256).save(target / "bmp" / f"{path.stem}-8.bmp")
        small.convert("1").save(target / "bmp" / f"{path.stem}-1.bmp")
        small.quantize(255).save(target / "gif" / f"{path.stem}.gif")
        small.quantize(7).save(target / "gif" / f"{path.stem}-7.gif", interlace=1)
        small.quantize(40).save(target / "gif" / f"{path.stem}-clear.gif", transparency=3)


with ThreadPoolExecutor(4) as pool:
    list(pool.map(make, *zip(*enumerate(sorted(source.glob("*.png"))))))

# Seven steps of every ink, then a photo separated for the printer. NOOPTIMIZE: every pixel through the table itself.
photo = Image.open(sorted(source.glob("*.png"))[-1]).convert("RGB")
for path in (target / "icc").glob("*.ic[cm]"):
    data = path.read_bytes()
    # The sRGB of Little CMS calls itself version 4, for which it darkens black on its own. As version 2 the colours stay as measured.
    second = bytearray(srgb)
    second[8:10] = 2, 0x10
    profile, screen = ImageCms.ImageCmsProfile(io.BytesIO(data)), ImageCms.ImageCmsProfile(io.BytesIO(bytes(second)))
    chart = Image.new("CMYK", (49, 49))
    chart.putdata([tuple(round(i // 7**ink % 7 * 255 / 6) for ink in range(4)) for i in range(7**4)])
    separated = ImageCms.profileToProfile(photo, screen, profile, renderingIntent=0, outputMode="CMYK")
    for name, picture in ("chart", chart.resize((392, 392), Image.Resampling.NEAREST)), ("photo", separated):
        file = path.with_name(f"{path.stem}-{name}.jpg")
        picture.save(file, quality=95, icc_profile=data)
        seen = ImageCms.buildTransform(profile, screen, "CMYK", "RGB", renderingIntent=0, flags=0x0100)
        ImageCms.applyTransform(Image.open(file), seen).save(file.with_suffix(".png"))
