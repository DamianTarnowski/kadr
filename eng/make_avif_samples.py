"""Makes the small AVIF files in tests/Kadr.Tests/Avif from drawn pictures. Needs Pillow 12 with AVIF, and ffmpeg
with libaom, SVT-AV1 and rav1e.

    python eng/make_avif_samples.py tests/Kadr.Tests/Avif

What Pillow cannot write is put together here from what it can: a grid of pictures, one with transparency for each part, and the clean aperture.
"""
import io
import math
import os
import struct
import subprocess
import sys

from PIL import Image, ImageCms, ImageDraw


def drawn(width, height, clear=False):
    """Slopes, a few shapes and thin lines: something for every way of predicting a block."""
    image = Image.new("RGBA", (width, height))
    for y in range(height):
        for x in range(width):
            wave = 40 * math.sin(x / 9 + y / 23)
            alpha = min(255, max(0, int(255 - 2 * math.hypot(x - width / 2, y - height / 2)))) if clear else 255
            image.putpixel((x, y), (int(60 + 150 * x / width + wave) & 255, int(200 * y / height + 30), int(200 - 120 * x / width + wave), alpha))
    draw = ImageDraw.Draw(image)
    draw.ellipse((width * 0.1, height * 0.2, width * 0.5, height * 0.8), fill=(230, 60, 40, 255))
    draw.rectangle((width * 0.55, height * 0.1, width * 0.9, height * 0.45), fill=(20, 90, 200, 255), outline=(255, 255, 255, 255))
    for i in range(6):
        draw.line((width * 0.5, height * 0.95, width * (0.5 + i * 0.09), height * 0.5), fill=(250, 220, 30, 255))
    return image if clear else image.convert("RGB")


def saved(image, **options):
    file = io.BytesIO()
    image.save(file, "AVIF", **options)
    return file.getvalue()


def box(name, *parts):
    body = b"".join(parts)
    return struct.pack(">I", len(body) + 8) + name.encode() + body


def boxes(data):
    at = 0
    while at < len(data):
        length, name = struct.unpack_from(">I4s", data, at)
        yield name.decode(), data[at + 8:at + length]
        at += length


def picture(file):
    """The data of the only picture in a file that Pillow wrote, and its av1C."""
    top = dict(boxes(file))
    inside = dict(boxes(top["meta"][4:]))
    configuration = dict(boxes(dict(boxes(inside["iprp"]))["ipco"]))["av1C"]
    return top["mdat"], configuration


def file(items, links, main=1):
    """An AVIF of items, each a type, its data and its properties. What starts with '-' is kept in the list itself, as grids are."""
    properties, known, place, names, inner, data = [], [], [], [], b"", b""
    for number, (kind, body, own) in enumerate(items, 1):
        indices = []
        for one in own:
            if one not in properties:
                properties.append(one)
            indices.append(properties.index(one) + 1)
        known.append(struct.pack(">HB", number, len(indices)) + bytes(i | (128 if properties[i - 1][4:8] in (b"av1C", b"clap", b"irot", b"imir") else 0) for i in indices))
        names.append(box("infe", struct.pack(">IHH", 2 << 24, number, 0), kind.encode(), b"\0"))
        inside = kind == "grid"
        place.append((number, inside, len(inner if inside else data), len(body)))
        if inside:
            inner += body
        else:
            data += body

    def meta(start):
        return box("meta", bytes(4),
                   box("hdlr", bytes(8), b"pict", bytes(13)),
                   box("pitm", struct.pack(">IH", 0, main)),
                   box("iloc", struct.pack(">IHH", 1 << 24, 0x4400, len(place)),
                       *(struct.pack(">HHHHII", n, inside, 0, 1, at + (0 if inside else start), length) for n, inside, at, length in place)),
                   box("iinf", struct.pack(">IH", 0, len(names)), *names),
                   box("iref", bytes(4), *(box(kind, struct.pack(">HH%dH" % len(to), first, len(to), *to)) for kind, first, to in links)),
                   box("iprp", box("ipco", *properties), box("ipma", struct.pack(">II", 0, len(known)), *known)),
                   box("idat", inner))

    head = box("ftyp", b"avif", bytes(4), b"avifmif1miaf")
    start = len(head) + len(meta(0)) + 8
    return head + meta(start) + box("mdat", data)


def size(width, height):
    return box("ispe", struct.pack(">III", 0, width, height))


ALPHA = box("auxC", bytes(4), b"urn:mpeg:mpegB:cicp:systems:auxiliary:alpha\0")


def grid(whole, side, parts, alpha):
    """The picture in squares. Transparency is one more grid, or belongs to each square ('each')."""
    width, height = whole.size
    down, across = -(-height // side), -(-width // side)
    padded = Image.new("RGBA", (across * side, down * side))
    padded.paste(whole)
    layout = struct.pack(">BBBBHH", 0, 0, down - 1, across - 1, width, height)
    items, links = [("grid", layout, [size(width, height)])], []
    cells = [padded.crop((x, y, x + side, y + side)) for y in range(0, down * side, side) for x in range(0, across * side, side)]
    for cell in cells:
        body, configuration = picture(saved(cell.convert("RGB"), **parts))
        items.append(("av01", body, [size(side, side), box("av1C", configuration)]))
    count = len(cells)
    links.append(("dimg", 1, list(range(2, count + 2))))
    if alpha == "one":
        items.append(("grid", layout, [size(width, height), ALPHA]))
        links += [("auxl", count + 2, [1]), ("dimg", count + 2, list(range(count + 3, count * 2 + 3)))]
    for i, cell in enumerate(cells):
        body, configuration = picture(saved(cell.getchannel("A"), quality=70, subsampling="4:0:0"))
        items.append(("av01", body, [size(side, side), box("av1C", configuration)] + ([ALPHA] if alpha == "each" else [])))
        if alpha == "each":
            links.append(("auxl", count + 2 + i, [i + 2]))
    return file(items, links)


def screen(width, height):
    """The same few letters again and again, as on a screen."""
    image = Image.new("RGB", (width, height), (245, 245, 248))
    draw = ImageDraw.Draw(image)
    for y in range(4, height - 10, 14):
        draw.text((6, y), "Kadr reads AVIF. Kadr reads AVIF." if y % 4 else "AVIF, Kadr, AVIF, Kadr, AVIF", fill=(20, 20, 30) if y % 3 else (190, 30, 30))
    draw.rectangle((0, height - 12, width, height), fill=(40, 90, 160))
    return image


def tiled(width, height):
    """The same small drawing side by side, with two boxes over it."""
    one = Image.new("RGB", (64, 48), (245, 245, 248))
    draw = ImageDraw.Draw(one)
    draw.text((3, 4), "Kadr reads", fill=(20, 20, 30))
    draw.text((3, 18), "AVIF files", fill=(190, 30, 30))
    draw.ellipse((40, 30, 58, 46), fill=(40, 120, 60))
    draw.line((2, 34, 36, 44), fill=(40, 90, 160), width=2)
    image = Image.new("RGB", (width, height))
    for y in range(0, height, 48):
        for x in range(0, width, 64):
            image.paste(one, (x, y))
    for x, y in ((100, 60), (420, 130)):
        ImageDraw.Draw(image).rectangle((x, y, x + 50, y + 30), fill=(230, 200, 60))
    return image


def main(out):
    os.makedirs(out, exist_ok=True)

    def write(name, data):
        open(os.path.join(out, name + ".avif"), "wb").write(data)
        print(name, len(data))

    photo, clear = drawn(97, 75), drawn(80, 66, True)
    write("plain", saved(photo, quality=60, speed=2))
    write("full-colour", saved(photo, quality=80, subsampling="4:4:4", speed=4))
    write("half-colour", saved(photo, quality=50, subsampling="4:2:2", range="limited", speed=4))
    write("grey", saved(photo.convert("L"), quality=60, subsampling="4:0:0"))
    write("exact", saved(photo.crop((0, 0, 40, 33)), quality=100, subsampling="4:4:4", speed=4, advanced={"lossless": "1"}))
    write("clear", saved(clear, quality=60))
    write("multiplied", saved(clear, quality=90, alpha_premultiplied=True))
    write("tiles", saved(drawn(300, 140), quality=30, tile_rows=1, tile_cols=1, autotiling=False, speed=6))
    turned = Image.Exif()
    turned[0x0112] = 6
    turned[0x8769] = {0x9003: "2026:12:31 23:59:00"}
    write("turned", saved(drawn(64, 40), quality=40, exif=turned))
    profile = ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes()
    write("profile", saved(drawn(40, 30), quality=40, icc_profile=profile))
    body, configuration = picture(saved(photo, quality=60, speed=2))
    clap = box("clap", struct.pack(">8i", 51, 1, 41, 1, -7, 1, 3, 1))
    write("cropped", file([("av01", body, [size(97, 75), box("av1C", configuration), clap, box("irot", b"\1")])], []))
    write("grid", grid(drawn(150, 100, True), 64, dict(quality=40), "one"))
    write("grid-each", grid(drawn(120, 64, True), 64, dict(quality=40, subsampling="4:4:4"), "each"))

    def ffmpeg(name, image, pixels, *options):
        path = os.path.join(out, name + ".avif")
        subprocess.run(["ffmpeg", "-hide_banner", "-loglevel", "error", "-y", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", "%dx%d" % image.size, "-i", "-",
                        "-frames:v", "1", "-pix_fmt", pixels, "-threads", "1", "-c:v", *options, "-bitexact", path], input=image.tobytes(), check=True)
        print(name, os.path.getsize(path))

    aom = ("libaom-av1", "-still-picture", "1", "-cpu-used", "3")
    ffmpeg("ten-bits", photo, "yuv420p10le", *aom, "-crf", "25")
    ffmpeg("twelve-bits", photo, "yuv444p12le", *aom, "-crf", "30", "-aom-params", "enable-qm=1:qm-min=0")
    ffmpeg("grain", photo, "yuv420p", *aom, "-crf", "40", "-aom-params", "film-grain-test=2")
    ffmpeg("screen", screen(200, 120), "yuv444p", *aom, "-crf", "30", "-aom-params", "tune-content=screen")
    # A block can only be copied from more than 256 pixels away, and libaom tries that only when it is given time.
    slow = ("libaom-av1", "-still-picture", "1", "-aom-params", "tune-content=screen", "-cpu-used")
    ffmpeg("copies", tiled(640, 192), "yuv420p", *slow, "2", "-crf", "24")
    ffmpeg("copies-full-colour", tiled(630, 150), "yuv444p", *slow, "1", "-crf", "40")
    ffmpeg("rav1e", drawn(130, 90), "yuv422p10le", "librav1e", "-qp", "90", "-speed", "3")
    ffmpeg("widened", drawn(256, 128), "yuv420p", "libsvtav1", "-crf", "35", "-preset", "6", "-svtav1-params", "superres-mode=1:superres-denom=13:superres-kf-denom=13")


main(sys.argv[1])
