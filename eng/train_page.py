"""Makes src/Kadr/Documents/Page.bin, the two small networks that tell a sheet of paper from everything else with four sides.

    python eng/train_page.py draw drawn/ 6000 [--grounds photos/]        photos of sheets drawn here, and of grounds without one; with --plain without folds and grain
    python eng/train_page.py vary LIST varied/ 8                         real ones again, each eight times in another way
    dotnet run --project eng/PageLab -c Release -- first LIST numbers.1  what the first network sees of the candidates in the photos of a list
    python eng/train_page.py first src/Kadr/Documents/Page.bin a.1 b.1 …
    dotnet run --project eng/PageLab -c Release -- second LIST numbers.2 what the second one sees of those the first has kept
    python eng/train_page.py second src/Kadr/Documents/Page.bin a.2 b.2 …

A list has a line for each photo: its name, its path and the corners from the upper left one round, as eight shares of width and height with commas between them, or "-" without a sheet;
tabs lie between the three. After "first" the program has to be built again, because the networks are part of the library. Needs torch, numpy and pillow. See docs/documents.md for the photos used.
"""
import argparse, math, multiprocessing, pathlib, struct
import numpy as np

FEATURES, FIRST_ROWS, SIDES, MIXED, AROUND, SECOND_ROWS = 28, 12, 20, 16, 4, 24 # as in PageFinder.cs and PageJudge.cs
TOGETHER = 2 * MIXED + FEATURES + AROUND
FONTS = "arial.ttf arialbd.ttf cour.ttf courbd.ttf consola.ttf lucon.ttf times.ttf timesbd.ttf calibri.ttf georgia.ttf verdana.ttf tahoma.ttf DejaVuSans.ttf DejaVuSansMono.ttf".split()
HANDS = "segoepr.ttf segoesc.ttf Inkfree.ttf comic.ttf DejaVuSerif-Italic.ttf".split()


# ---- Drawing

def font(names, size, r):
    from PIL import ImageFont
    for name in r.permutation(names):
        try: return ImageFont.truetype(str(name), max(5, int(size)))
        except OSError: pass
    return ImageFont.load_default(max(5, int(size)))


def words(r, most):
    letters = "aaabcdeeeefghiiijklmnnooprrsstttuvwyz"
    text = ""
    while len(text) < most:
        word = "".join(r.choice(list(letters), int(r.integers(2, 10))))
        text += (str(int(r.integers(1, 9999))) if r.random() < 0.15 else word.capitalize() if r.random() < 0.2 else word) + " "
    return text[:most]


def noise(r, height, width, size, soft=True):
    """Even noise from -1 to 1 whose spots are about so many pixels wide."""
    from PIL import Image
    small = r.random((max(2, int(height / size) + 2), max(2, int(width / size) + 2))).astype(np.float32) * 2 - 1
    return np.asarray(Image.fromarray(small).resize((width, height), Image.BICUBIC if soft else Image.NEAREST))


def sheet(r):
    """The paper by itself, as an array of levels, and what kind it is."""
    from PIL import Image, ImageDraw
    kind = r.choice(["receipt", "letter", "form", "note", "ticket", "magazine"], p=[0.42, 0.18, 0.13, 0.08, 0.09, 0.1])
    if kind == "receipt": width, height = 360, int(360 * math.exp(r.uniform(0, math.log(3.6) if r.random() < 0.75 else math.log(7.5))))
    elif kind == "ticket": width, height = (lambda a: (a, int(a * r.uniform(0.35, 0.8))))(700)
    else: width, height = 640, int(640 * (1.414 if r.random() < 0.6 else r.uniform(0.7, 1.6)))
    paper = np.array([250, 249, 245]) - r.uniform(0, 14, 3)
    if r.random() < (0.5 if kind == "ticket" else 0.12): paper = np.array([[250, 244, 170], [250, 200, 205], [190, 225, 245], [200, 238, 200], [238, 222, 190], [245, 175, 90]][r.integers(6)]) - r.uniform(0, 15, 3)
    image = Image.new("RGB", (width, height), tuple(int(c) for c in paper))
    d = ImageDraw.Draw(image)
    ink = tuple(int(c) for c in (r.uniform(10, 110, 3) if r.random() < 0.3 else np.full(3, r.uniform(10, 100)) + r.uniform(-8, 8, 3)))
    margin = int(width * r.uniform(0.02, 0.12))
    y = int(margin * r.uniform(0.3, 2))
    if kind == "receipt":
        size = r.uniform(12, 24)
        face, bold = font(FONTS, size, r), font(FONTS, size * r.uniform(1.2, 2), r)
        while y < height - size:
            what = r.random()
            if what < 0.12: d.text((width / 2, y), words(r, int(r.integers(5, 22))), ink, bold, anchor="ma"); y += size
            elif what < 0.35: d.text((width / 2, y), words(r, int(r.integers(8, 28))), ink, face, anchor="ma")
            elif what < 0.72:
                d.text((margin, y), words(r, int(r.integers(5, 20))), ink, face)
                d.text((width - margin, y), f"{r.uniform(0, 200):.2f}", ink, face, anchor="ra")
            elif what < 0.8:
                if r.random() < 0.5: d.line((margin, y + size / 2, width - margin, y + size / 2), ink, int(r.integers(1, 5)))
                else: d.text((margin, y), ("-" if r.random() < 0.5 else "*") * int(width / size * 2.4), ink, face)
            elif what < 0.83 and y < height - 90:
                x = margin * 2
                while x < width - 2 * margin: w = int(r.integers(1, 6)); d.rectangle((x, y, x + w, y + 60), ink); x += w + int(r.integers(1, 7))
                y += 55
            elif what < 0.9: y += size * r.uniform(0, 3)
            y += size * r.uniform(1.1, 1.5)
    elif kind == "ticket":
        if r.random() < 0.6: # a pattern all over
            other = tuple(int(c) for c in np.clip(paper - r.uniform(10, 70, 3), 0, 255))
            for x in range(-height, width, int(r.integers(6, 30))): d.line((x, 0, x + height * r.uniform(0.9, 1.1), height), other, int(r.integers(1, 5)))
        for _ in range(int(r.integers(4, 14))): d.text((r.uniform(margin, width * 0.7), r.uniform(0, height * 0.9)), words(r, int(r.integers(4, 26))), ink, font(FONTS, r.uniform(12, 40), r))
        if r.random() < 0.5: d.rectangle((0, 0, width, height * r.uniform(0.08, 0.25)), tuple(int(c) for c in r.uniform(20, 220, 3)))
    elif kind == "note":
        size = r.uniform(22, 40)
        face = font(HANDS, size, r)
        if r.random() < 0.6:
            for line in np.arange(size, height, size * 1.25): d.line((0, line, width, line), (170, 190, 220), 1)
            if r.random() < 0.4:
                for line in np.arange(size, width, size * 1.25): d.line((line, 0, line, height), (170, 190, 220), 1)
        while y < height * r.uniform(0.3, 0.95): d.text((margin + r.uniform(0, 20), y), words(r, int(r.integers(8, width / size * 1.8))), (20, 30, 120) if r.random() < 0.6 else ink, face); y += size * 1.25
    else:
        size = r.uniform(9, 17)
        face = font(FONTS, size, r)
        if r.random() < 0.7: d.text((margin, y), words(r, int(r.integers(5, 22))), ink, font(FONTS, size * r.uniform(1.6, 3.5), r)); y += int(size * 4)
        columns = int(r.integers(1, 4)) if kind == "magazine" else 1
        wide = (width - 2 * margin) / columns
        for column in range(columns):
            at, left = y, margin + column * wide
            while at < height - margin:
                what = r.random()
                if what < (0.16 if kind == "magazine" else 0.03):
                    tall = r.uniform(40, 220)
                    d.rectangle((left, at, left + wide - 12, min(height - margin, at + tall)), tuple(int(c) for c in r.uniform(20, 230, 3)))
                    for _ in range(6): a, b = r.uniform(left, left + wide - 40), r.uniform(at, max(at + 1, min(height - margin - 20, at + tall - 20))); d.ellipse((a, b, a + r.uniform(5, 30), b + r.uniform(5, 20)), tuple(int(c) for c in r.uniform(0, 255, 3)))
                    at += tall + size
                elif what < 0.12 and kind == "form":
                    rows, cells = int(r.integers(2, 9)), int(r.integers(2, 6))
                    tall = size * r.uniform(1.4, 2.6)
                    for k in range(rows + 1): d.line((left, at + k * tall, left + wide, at + k * tall), ink, 1)
                    for k in range(cells + 1): d.line((left + wide * k / cells, at, left + wide * k / cells, at + rows * tall), ink, 1)
                    for k in range(rows * cells):
                        if r.random() < 0.7: d.text((left + wide * (k % cells) / cells + 4, at + k // cells * tall + 2), words(r, max(2, int(wide / cells / size * 1.2))), ink, face)
                    at += (rows + 1) * tall
                elif what < 0.22: at += size * r.uniform(1, 5)
                else: d.text((left, at), words(r, int((wide - 10) / size * 1.9 * (1 if r.random() < 0.8 else r.uniform(0.2, 1)))), ink, face); at += size * 1.35
        if kind == "magazine" and r.random() < 0.4: image.paste(tuple(int(c) for c in r.uniform(20, 240, 3)), (0, 0, width, int(height * r.uniform(0.05, 0.3))))
    if r.random() < 0.15: a, b, c = r.uniform(0, width), r.uniform(0, height), r.uniform(20, 70); d.ellipse((a - c, b - c, a + c, b + c), None, (190, 40, 50), 5)
    return np.asarray(image, np.float32), kind


def ground(r, height, width, photos):
    """What the sheet lies on, sometimes about as light as the paper."""
    from PIL import Image, ImageDraw, ImageOps
    y, x = np.mgrid[0:height, 0:width].astype(np.float32)
    if photos and r.random() < 0.4:
        photo = ImageOps.exif_transpose(Image.open(photos[r.integers(len(photos))])).convert("RGB")
        a, b = photo.size
        part = r.uniform(0.3, 1)
        left, top = r.uniform(0, a * (1 - part)), r.uniform(0, b * (1 - part))
        photo = photo.crop((int(left), int(top), int(left + a * part), int(top + b * part)))
        if r.random() < 0.5: photo = photo.transpose(Image.ROTATE_90)
        photo = np.asarray(ImageOps.fit(photo, (width, height), Image.BICUBIC), np.float32)
        return photo if r.random() < 0.5 else photo[:, ::-1]
    kind = r.choice(["plain", "wood", "cloth", "tiles", "stone", "weave", "bright"], p=[0.17, 0.25, 0.08, 0.1, 0.12, 0.08, 0.2])
    colour = r.uniform(15, 200, 3) if r.random() < 0.4 else np.clip(np.full(3, r.uniform(15, 200)) + r.uniform(-25, 25, 3), 5, 235)
    turn = r.uniform(0, math.pi) if r.random() < 0.5 else r.choice([0, math.pi / 2]) + r.normal(0, 0.05)
    along, across = x * math.cos(turn) + y * math.sin(turn), y * math.cos(turn) - x * math.sin(turn)
    if kind == "wood":
        colour = np.array([[120, 80, 50], [160, 115, 75], [200, 165, 120], [70, 45, 30], [225, 205, 175], [110, 95, 80]][r.integers(6)]) + r.uniform(-12, 12, 3)
        waves = across + 14 * noise(r, height, width, 180) + 3 * noise(r, height, width, 40)
        shade = 0.07 * np.sin(waves / r.uniform(2, 9)) + 0.09 * np.sin(waves / r.uniform(12, 60)) + 0.05 * noise(r, height, width, 3)
        if r.random() < 0.6:
            wide = r.uniform(60, 260)
            shade = shade + 0.1 * np.sin(np.floor(across / wide) * 12.9) - 0.5 * (across % wide < r.uniform(1, 5))
    elif kind == "cloth":
        wide = r.uniform(15, 90)
        shade = 0.25 * ((along // wide % 2) + (across // wide % 2) - 1)
        if r.random() < 0.5: shade = shade * (along // wide % 2)
    elif kind == "tiles":
        wide = r.uniform(70, 330)
        line = r.uniform(2, 7)
        shade = r.uniform(-0.5, 0.4) * ((along % wide < line) | (across % wide < line)) + 0.05 * noise(r, height, width, 30)
    elif kind == "stone": shade = 0.18 * noise(r, height, width, r.uniform(2, 6)) + 0.12 * noise(r, height, width, 25)
    elif kind == "weave": shade = 0.12 * np.sin(along / r.uniform(0.8, 3)) * np.sin(across / r.uniform(0.8, 3)) + 0.05 * noise(r, height, width, 60)
    elif kind == "bright": colour, shade = np.full(3, r.uniform(185, 246)) + r.uniform(-9, 6, 3), 0.02 * noise(r, height, width, 200)
    else: shade = 0.04 * noise(r, height, width, 150)
    result = colour * (1 + np.asarray(shade, np.float32))[..., None]
    # Other things on the table.
    image = Image.fromarray(np.clip(result, 0, 255).astype(np.uint8))
    d = ImageDraw.Draw(image)
    for _ in range(int(r.integers(0, 6)) if r.random() < 0.6 else 0):
        a, b, size, tilt = r.uniform(0, width), r.uniform(0, height), r.uniform(20, 380), r.uniform(0, math.pi)
        fill = tuple(int(c) for c in (r.uniform(0, 255, 3) if r.random() < 0.6 else np.full(3, r.uniform(0, 255))))
        shape = r.random()
        if shape < 0.5:
            long = size * r.uniform(0.2, 1)
            p = [(a + u * size * math.cos(tilt) - v * long * math.sin(tilt), b + u * size * math.sin(tilt) + v * long * math.cos(tilt)) for u, v in ((-1, -1), (1, -1), (1, 1), (-1, 1))]
            d.polygon(p, fill)
            if r.random() < 0.4: d.polygon([(a + (u - a) * 0.8, b + (v - b) * 0.8) for u, v in p], tuple(int(c) for c in r.uniform(0, 255, 3)))
        elif shape < 0.75: d.ellipse((a - size / 2, b - size / 2, a + size / 2, b + size / 2 * r.uniform(0.5, 1)), fill)
        else: d.line([(a + k * size / 3, b + r.uniform(-80, 80)) for k in range(7)], fill, int(r.integers(3, 16)), joint="curve")
    if r.random() < 0.25: # the end of the table
        a, tilt = r.uniform(-0.45, 0.45) * max(width, height), r.uniform(0, 2 * math.pi)
        far = (x - width / 2) * math.cos(tilt) + (y - height / 2) * math.sin(tilt) > abs(a) + 0.12 * max(width, height)
        result = np.where(far[..., None], r.uniform(0, 230, 3), np.asarray(image, np.float32))
        return result.astype(np.float32)
    return np.asarray(image, np.float32)


def corners_of(r, width, height, shape, least=0.35, close=0.08):
    """Where a sheet of so many times its width in height lies: seen by a camera that is tilted, turned and moved."""
    for _ in range(200):
        turn = r.normal(0, 0.1) if r.random() < 0.75 else r.uniform(-math.pi, math.pi)
        if r.random() < 0.12: turn += math.pi / 2
        tilt, sway = (r.normal(0, 0.12), r.normal(0, 0.1)) if r.random() < 0.6 else (r.uniform(-0.9, 0.9), r.uniform(-0.5, 0.5))
        p = np.array([(-1, -shape), (1, -shape), (1, shape), (-1, shape)]) / math.hypot(1, shape)
        p = p @ np.array([[math.cos(turn), math.sin(turn)], [-math.sin(turn), math.cos(turn)]])
        px, pz = p[:, 0] * math.cos(sway), p[:, 0] * math.sin(sway)
        py, pz = p[:, 1] * math.cos(tilt) - pz * math.sin(tilt), p[:, 1] * math.sin(tilt) + pz * math.cos(tilt)
        away = 3.2 + pz
        p = np.stack([px / away, py / away], 1)
        p -= (p.max(0) + p.min(0)) / 2
        size = (p.max(0) - p.min(0))
        most = min(width / size[0], height / size[1])
        what = r.random() # some reach out of the photo
        scale = most * (r.uniform(least, 0.98) if what < 0.83 - close else r.uniform(0.9, 1.08) if what < 1 - close else r.uniform(1, 1.35))
        room = np.maximum(0, np.array([width, height]) - size * scale) / 2
        p = p * scale + np.array([width, height]) / 2 + room * r.uniform(-1, 1, 2) * r.choice([0.4, 1])
        if what >= 1 - close: p += np.array([width, height]) * r.uniform(-0.12, 0.12, 2)
        # Sides in the photo: a sheet of which all four corners are outside cannot be found by anyone.
        q = p / [width, height]
        inside = ((q > 0.005) & (q < 0.995)).all(1).sum()
        if inside >= 2 and q.min() > -0.35 and q.max() < 1.35: return p
    return np.array([(0.2 * width, 0.2 * height), (0.8 * width, 0.2 * height), (0.8 * width, 0.8 * height), (0.2 * width, 0.8 * height)])


def homography(p):
    """From places in the photo to the unit square."""
    rows, to = [], []
    for (x, y), (u, v) in zip(p, ((0, 0), (1, 0), (1, 1), (0, 1))):
        rows += [[x, y, 1, 0, 0, 0, -u * x, -u * y], [0, 0, 0, x, y, 1, -v * x, -v * y]]
        to += [u, v]
    return np.append(np.linalg.solve(np.array(rows), np.array(to)), 1).reshape(3, 3)


def lay(r, picture, paper, corners, kind, plain=False):
    """Puts the sheet on the ground: bent a little, folded, crumpled, with its own small shadow. A plain one is none of that."""
    height, width = picture.shape[:2]
    y, x = np.mgrid[0:height, 0:width].astype(np.float32)
    h = homography(corners)
    w = h[2, 0] * x + h[2, 1] * y + h[2, 2]
    w = np.where(w > 1e-3, w, 1e-3)
    u, v = (h[0, 0] * x + h[0, 1] * y + h[0, 2]) / w, (h[1, 0] * x + h[1, 1] * y + h[1, 2]) / w
    bend, rough = (0, 0) if plain else (r.uniform(0, 0.014) if r.random() < 0.7 else r.uniform(0.01, 0.035), 0.002)
    u, v = (u + bend * np.sin(v * r.uniform(1, 5) + r.uniform(0, 6)) * np.float32(r.uniform(-1, 1)) + rough * noise(r, height, width, 12),
            v + bend * np.sin(u * r.uniform(1, 4) + r.uniform(0, 6)) * np.float32(r.uniform(-1, 1)) + rough * noise(r, height, width, 12))
    if kind == "receipt" and not plain and r.random() < 0.3: v = np.where(v > 0.5, v + 0.004 * np.abs((u * r.uniform(20, 60)) % 1 - 0.5), v) # torn off along teeth
    rounded = r.uniform(0.01, 0.04) if r.random() < 0.1 and not plain else 0
    if rounded: # corners bent over
        a, b = np.minimum(u, 1 - u), np.minimum(v, 1 - v)
        cut = a + b * r.uniform(0.6, 1.6) < rounded
    away = np.maximum(np.maximum(-u, u - 1), np.maximum(-v, v - 1))
    step = np.hypot(*np.gradient(away)) + 1e-6 # shares of the sheet in a pixel
    cover = np.clip(0.5 - away / step, 0, 1)
    if rounded: cover = np.where(cut, 0, cover)
    # The shadow the sheet throws.
    drop = 0 if plain else r.uniform(0, 0.35)
    if drop > 0.1:
        dx, dy = (int(c) for c in r.uniform(-9, 9, 2))
        thrown = np.roll(np.roll(np.clip(0.5 - (away - 0.005) / (step * r.uniform(1, 8)), 0, 1), dx, 1), dy, 0)
        picture *= (1 - drop * thrown)[..., None]
    tall, wide = paper.shape[:2]
    a, b = np.clip(u * wide - 0.5, 0, wide - 1.001), np.clip(v * tall - 0.5, 0, tall - 1.001)
    # Taken from a smaller copy where the sheet is far away, so that letters turn grey and do not flicker.
    from PIL import Image
    less = max(1, tall / max(1, np.linalg.norm(corners[3] - corners[0])))
    if less > 1.3:
        paper = np.asarray(Image.fromarray(paper.astype(np.uint8)).resize((max(8, int(wide / less)), max(8, int(tall / less))), Image.BOX), np.float32)
        a, b = np.clip(u * paper.shape[1] - 0.5, 0, paper.shape[1] - 1.001), np.clip(v * paper.shape[0] - 0.5, 0, paper.shape[0] - 1.001)
    i, j = a.astype(np.int32), b.astype(np.int32)
    fa, fb = (a - i)[..., None], (b - j)[..., None]
    seen = (paper[j, i] * (1 - fa) + paper[j, i + 1] * fa) * (1 - fb) + (paper[j + 1, i] * (1 - fa) + paper[j + 1, i + 1] * fa) * fb
    light = np.ones_like(u)
    for _ in range(int(r.integers(1, 4)) if r.random() < 0.4 and not plain else 0): # folds: each part catches the light in its own way, and the fold itself is a line
        place = (v if r.random() < 0.7 else u) + r.uniform(-0.08, 0.08) * (u if r.random() < 0.5 else v)
        at = r.uniform(0.15, 0.9)
        light = light * np.where(place > at, r.uniform(0.72, 1.08), 1) * (1 - r.uniform(-0.1, 0.25) * np.exp(-((place - at) / r.uniform(0.002, 0.012)) ** 2))
    if r.random() < (0.5 if plain else 0.18): # a shadow in which one end of the paper is just like the ground
        tilt = v + r.uniform(-0.04, 0.04) * u if r.random() < 0.8 else u + r.uniform(-0.04, 0.04) * v
        tilt = tilt if r.random() < 0.7 else 1 - tilt
        like = np.clip(np.median(picture[::7, ::7], (0, 1)) / np.median(paper[::7, ::7], (0, 1)) * r.uniform(0.94, 1.06), 0.1, 1.05)
        if r.random() < 0.3: like = np.full(3, like.mean())
        dark = np.clip((tilt - r.uniform(0.45, 0.92)) / r.choice([0.003, 0.02]) + 0.5, 0, 1)
        seen = seen * (1 - (1 - like) * dark[..., None]).astype(np.float32)
    if r.random() < 0.45 and not plain: # crumpled
        rough = r.uniform(0.02, 0.16)
        light = light * (1 + rough * noise(r, height, width, r.uniform(15, 70)) + rough * 0.5 * np.sign(noise(r, height, width, r.uniform(20, 80))) * np.abs(noise(r, height, width, 40)))
    if r.random() < 0.4 and not plain: light = light * (1 + r.uniform(-0.25, 0.25) * (np.clip(v, 0, 1) - 0.5) + r.uniform(-0.25, 0.25) * (np.clip(u, 0, 1) - 0.5)) # rolled up
    picture[:] = picture * (1 - cover[..., None]) + np.clip(seen * light[..., None], 0, 255) * cover[..., None]


def hand(r, picture, corners):
    """Fingers over a side."""
    from PIL import Image, ImageDraw, ImageFilter
    height, width = picture.shape[:2]
    mask = Image.new("L", (width, height))
    d = ImageDraw.Draw(mask)
    side = r.integers(4)
    a, b = corners[side], corners[(side + 1) % 4]
    size = max(width, height)
    outward = np.array([(b - a)[1], -(b - a)[0]]) / (np.linalg.norm(b - a) + 1e-6)
    place, wide = r.uniform(0.1, 0.9), size * r.uniform(0.03, 0.07)
    for k in range(int(r.integers(1, 5))):
        tip = a + (b - a) * place + (b - a) / (np.linalg.norm(b - a) + 1e-6) * wide * 1.15 * k - outward * size * r.uniform(0.02, 0.12)
        root = tip + outward * size * 0.5
        d.line([tuple(tip), tuple(root)], 255, int(wide))
        d.ellipse((tip[0] - wide / 2, tip[1] - wide / 2, tip[0] + wide / 2, tip[1] + wide / 2), 255)
    mask = np.asarray(mask.filter(ImageFilter.GaussianBlur(1)), np.float32)[..., None] / 255
    skin = np.array([[224, 172, 145], [198, 140, 108], [140, 90, 65], [90, 60, 45]][r.integers(4)], np.float32) * (1 + 0.12 * noise(r, height, width, 30))[..., None]
    picture[:] = picture * (1 - mask) + skin * mask


def lamp(r, height, width):
    """Light that is stronger on one side, and shadows with an edge."""
    y, x = np.mgrid[0:height, 0:width].astype(np.float32)
    turn = r.uniform(0, 2 * math.pi)
    along = ((x - width / 2) * math.cos(turn) + (y - height / 2) * math.sin(turn)) / max(width, height)
    light = 1 + r.uniform(0, 0.6) * along if r.random() < 0.7 else np.ones_like(x)
    if r.random() < 0.4: light = light * (1 - r.uniform(0.1, 0.9) * (((x / width - r.uniform(0.3, 0.7)) ** 2 + (y / height - r.uniform(0.3, 0.7)) ** 2)))
    for _ in range(int(r.integers(1, 3)) if r.random() < 0.5 else 0):
        turn = r.uniform(0, 2 * math.pi) if r.random() < 0.6 else r.integers(4) * math.pi / 2 + r.normal(0, 0.12)
        along = (x - width * r.uniform(0.15, 0.85)) * math.cos(turn) + (y - height * r.uniform(0.15, 0.85)) * math.sin(turn) + 12 * noise(r, height, width, 150) * r.uniform(0, 1)
        dark = np.clip(along / r.choice([2, 5, 15, 60]) + 0.5, 0, 1)
        if r.random() < 0.35: dark = dark * np.clip((np.abs(x * math.sin(turn) - y * math.cos(turn) - r.uniform(-0.3, 0.7) * width) - r.uniform(0.1, 0.4) * width) / -5, 0, 1) # of a phone
        light = light * (1 - r.uniform(0.15, 0.65) * dark)
    colour = np.array([1, 1, 1]) if r.random() < 0.4 else np.array([1, r.uniform(0.8, 1), r.uniform(0.5, 1.02)])
    return (np.clip(light, 0.12, 2)[..., None] * colour).astype(np.float32) * r.uniform(0.6, 1.02)


def one(job):
    from PIL import Image, ImageFilter
    number, folder, photos, plain = job
    r = np.random.default_rng(90000 + number)
    width, height = [(480, 640), (640, 480), (360, 640), (640, 360), (520, 520)][r.choice(5, p=[0.5, 0.18, 0.17, 0.08, 0.07])]
    if plain:
        # As if made on a computer: one colour, straight sides.
        paper, kind = sheet(r)
        colour = np.full(3, r.uniform(20, 190)) if r.random() < 0.6 else r.uniform(20, 190, 3)
        picture = np.tile(colour.astype(np.float32), (height, width, 1))
        picture[..., 0] += 12 * np.sin(np.arange(width, dtype=np.float32) / r.uniform(8, 60)) * (r.random() < 0.5)
        corners = corners_of(r, width, height, paper.shape[0] / paper.shape[1])
        lay(r, picture, paper, corners, kind, True)
        image = Image.fromarray(np.clip(picture + r.integers(-2, 3, (height, width, 1)) * (r.random() < 0.5), 0, 255).astype(np.uint8))
        file = pathlib.Path(folder) / f"{number:05}.png"
        image.save(file)
        return f"{kind}-{number:05}\t{file.as_posix()}\t" + ",".join(f"{a / b:.6f}" for p in corners for a, b in zip(p, (width, height))) + "\n"
    picture = ground(r, height, width, photos).copy()
    corners, kind = None, "none"
    if r.random() < 0.8:
        paper, kind = sheet(r)
        if r.random() < 0.12: # another one below it, most of it covered
            other, its = sheet(r)
            corners = corners_of(r, width, height, paper.shape[0] / paper.shape[1], *((0.6, 0.35) if kind == "receipt" and r.random() < 0.7 else (0.35, 0.08)))
            lay(r, picture, other, corners + r.normal(0, 0.02, 2) * max(width, height) + r.normal(0, 0.012, (4, 2)) * max(width, height), its)
        else: corners = corners_of(r, width, height, paper.shape[0] / paper.shape[1], *((0.6, 0.35) if kind == "receipt" and r.random() < 0.7 else (0.35, 0.08)))
        lay(r, picture, paper, corners, kind)
        if r.random() < 0.13: hand(r, picture, corners)
    picture *= lamp(r, height, width)
    picture = np.clip(picture, 0, 255)
    image = Image.fromarray(picture.astype(np.uint8))
    if r.random() < 0.5: image = image.filter(ImageFilter.GaussianBlur(r.uniform(0.3, 1.8)))
    grain = r.uniform(0, 9)
    picture = np.asarray(image, np.float32) + r.normal(0, grain, picture.shape) * r.uniform(0.4, 1) + (noise(r, height, width, 2)[..., None] * grain * 0.5)
    file = pathlib.Path(folder) / f"{number:05}.jpg"
    Image.fromarray(np.clip(picture, 0, 255).astype(np.uint8)).save(file, quality=int(r.integers(45, 95)))
    return f"{kind}-{number:05}\t{file.as_posix()}\t" + ("-" if corners is None else ",".join(f"{a / b:.6f}" for p in corners for a, b in zip(p, (width, height)))) + "\n"


def draw(a):
    folder = pathlib.Path(a.folder)
    folder.mkdir(parents=True, exist_ok=True)
    photos = sorted(str(p) for p in pathlib.Path(a.grounds).glob("*.jpg")) if a.grounds else []
    with multiprocessing.Pool(a.processes) as pool: lines = pool.map(one, [(i, a.folder, photos, a.plain) for i in range(a.start, a.start + a.count)], 8)
    with open(folder.with_suffix(".tsv"), "a" if a.start else "w", encoding="utf8", newline="\n") as f: f.writelines(lines)


# ---- Learning

GOOD, UNSURE = 0.92, 0.8 # how much of what the sheet and the candidate cover is common to both, for a right one, and below which it is a wrong one
CUT = 0.9 # a candidate that keeps less of the sheet than this is worse than others that are wrong


class Mix:
    """What each number adds by itself, and mixtures of them that add where they are above zero. Several networks learn side by side, each from other photos."""
    def __init__(self, torch, networks, numbers, rows, first):
        self.torch = torch
        self.direct = torch.zeros(networks, numbers, requires_grad=True)
        self.rows = (torch.randn(1, numbers, rows) * (2 / numbers) ** 0.5).repeat(networks, 1, 1).requires_grad_()
        self.adds = (torch.randn(1, rows, 1) * 0.3).repeat(networks, 1, 1).requires_grad_()
        self.sides = (torch.randn(1, SIDES, MIXED) * (2 / SIDES) ** 0.5).repeat(networks, 1, 1).requires_grad_() if not first else None
        self.all = [x for x in (self.direct, self.rows, self.adds, self.sides) if x is not None]

    def __call__(self, x):
        torch = self.torch
        x = x.expand(len(self.direct), -1, -1)
        if self.sides is not None:
            n = x.shape[1]
            made = torch.relu(torch.bmm(x[:, :, :4 * SIDES].reshape(len(x), n * 4, SIDES), self.sides)).view(len(x), n, 4, MIXED)
            x = torch.cat([made.sum(2), made.amax(2), x[:, :, 4 * SIDES:]], 2)
        return (torch.bmm(x, self.direct[..., None]) + torch.bmm(torch.relu(torch.bmm(x, self.rows)), self.adds))[..., 0]

    def numbers(self, which):
        parts = [] if self.sides is None else [self.sides[which].T.reshape(-1)]
        rows = self.torch.cat([self.rows[which].T, self.adds[which]], 1)
        return self.torch.cat(parts + [self.direct[which], rows.reshape(-1)]).detach().numpy().astype("<f4")


def learn(a):
    import torch
    first = a.which == "first"
    columns = 3 + (FEATURES if first else 4 * SIDES + FEATURES + AROUND)
    torch.manual_seed(a.seed)
    # A file may be followed by how much each of its photos counts and by "!" when it is only looked at in the end.
    parts, names, count = [], [], 0
    for text in a.files:
        name, _, weight = text.rstrip("!").partition("=")
        x = np.fromfile(name, "<f4", pathlib.Path(name).stat().st_size // 4 // columns * columns).reshape(-1, columns)
        lines = pathlib.Path(name).with_suffix(".tsv").read_text(encoding="utf8").splitlines()
        shown = text.endswith("!")
        names.append((pathlib.Path(name).stem, count, count + len(lines), shown, np.array([line.endswith("\t-") for line in lines]), [line.split("\t")[0] for line in lines]))
        parts.append((x, count, 0.0 if shown else float(weight or 1)))
        count += len(lines)
    x = torch.from_numpy(np.concatenate([p[0] for p in parts]))
    image = torch.from_numpy(np.concatenate([p[0][:, 0].astype(np.int64) + p[1] for p in parts]))
    order = torch.argsort(image, stable=True)
    x, image = x[order], image[order]
    weight = torch.zeros(count)
    for (_, begin, end, _, _, _), (_, _, w) in zip(names, parts): weight[begin:end] = w
    alike, kept, x = x[:, 1], x[:, 2], x[:, 3:].contiguous()
    # Networks from 1 on are each kept from a part of the real photos, and are judged by that part. Frames of the same page stay together.
    folds = a.folds
    held = torch.full((count,), -1)
    for name, begin, end, shown, _, keys in names:
        if name.startswith(("sib", "smart")): held[begin:end] = torch.tensor([sum(ord(c) * (i + 1) for i, c in enumerate(k.split("~")[0].split("-")[-2 if "-" in k else 0])) % max(1, folds) for k in keys])
    model = Mix(torch, folds + 1, x.shape[1] if first else TOGETHER, FIRST_ROWS if first else SECOND_ROWS, first)
    learns = torch.stack([weight] + [weight * (held != k) for k in range(folds)])
    good, bad = alike >= GOOD, alike < UNSURE
    harm = torch.where(bad & (alike > 0) & (kept < CUT), a.cut, 0.0) + (torch.where(bad, a.margin, 0.0))
    start = torch.searchsorted(image, torch.arange(count + 1))
    optimizer = torch.optim.AdamW(model.all, 4e-3, weight_decay=a.decay)
    steps = a.steps
    turn = torch.optim.lr_scheduler.OneCycleLR(optimizer, 6e-3, steps, pct_start=0.15)
    chosen = torch.nonzero((weight > 0) & (start[1:] > start[:-1]))[:, 0]
    chance = weight[chosen] ** 0.5
    learns = learns / weight.clamp_min(1e-9) ** 0.5 # often looked at, and each time weighed
    import time
    begun = time.time()
    for step in range(steps):
        photos = chosen[torch.multinomial(chance, min(a.batch, len(chosen)))]
        size = start[photos + 1] - start[photos]
        own = torch.repeat_interleave(torch.arange(len(photos)), size)
        rows = torch.arange(int(size.sum())) - torch.repeat_interleave(torch.cumsum(size, 0) - size, size) + torch.repeat_interleave(start[photos], size)
        score = model(x[rows][None])
        # One of them is the sheet, or there is none, which has the score of zero.
        g, b = good[rows], bad[rows]
        def total(mask, plus, none):
            s = torch.where(mask, score + plus, torch.tensor(-1e4))
            top = torch.zeros(len(score), len(photos)).scatter_reduce(1, own.expand(len(score), -1), s.detach(), "amax", include_self=False).clamp_min(-1e3)
            if none: top = top.clamp_min(0)
            sums = torch.zeros(len(score), len(photos)).index_add(1, own, torch.exp(s - top[:, own]))
            return top + torch.log(sums + (torch.exp(-top) if none else 1e-30))
        # Of several right ones that lie nearly the same, the closest should win.
        near = torch.where(g, alike[rows] / 0.01, torch.tensor(-1e4))
        most = torch.zeros(len(photos)).scatter_reduce(0, own, near, "amax", include_self=False)
        near = torch.where(g, torch.exp(near - most[own]), torch.tensor(0.0))
        near = near / torch.zeros(len(photos)).index_add(0, own, near).clamp_min(1e-9)[own]
        has = torch.zeros(len(photos), dtype=torch.long).index_add(0, own, g.long()) > 0
        right, others = total(g, 0.0, False), total(b, harm[rows], True)
        top = torch.maximum(right, others)
        loss = torch.where(has, top + torch.log(torch.exp(right - top) + torch.exp(others - top)) - right, others)
        if a.close: loss = loss + a.close * torch.zeros_like(loss).index_add(1, own, near * (right[:, own] - score) * g)
        w = learns[:, photos]
        loss = (loss * w).sum() / w.sum() * len(w)
        optimizer.zero_grad(); loss.backward(); torch.nn.utils.clip_grad_norm_(model.all, 5.0); optimizer.step(); turn.step()
        if step % (steps // 8) == 0 or step == steps - 1: print(step, f"{loss.item() / len(w):.4f} {time.time() - begun:.0f}s", flush=True)
    with torch.no_grad(): scores = torch.cat([model(x[i:i + 200_000][None]) for i in range(0, len(x), 200_000)], 1).numpy()
    alike, kept, image, start = alike.numpy(), kept.numpy(), image.numpy(), start.numpy()
    for name, begin, end, shown, none, keys in names:
        real = held[begin] >= 0 and folds > 0
        line = f"{name:<12} {end - begin:5} photos"
        best = []
        for i in range(begin, end):
            s, e = start[i], start[i + 1]
            if s == e: best.append((-99, 0, 1, -1)); continue
            mine = scores[int(held[i]) + 1 if real else 0, s:e]
            k = int(mine.argmax())
            place = np.nonzero(alike[s:e][np.argsort(-mine)] >= 0.9)[0]
            best.append((mine[k], alike[s + k], kept[s + k], place[0] if len(place) else -1))
        best = np.array(best)
        if first: print(line, "a right one", (best[:, 3] >= 0).sum(), "first", (best[:, 3] == 0).sum(), "in 12", ((best[:, 3] >= 0) & (best[:, 3] < 12)).sum(), "in 24", ((best[:, 3] >= 0) & (best[:, 3] < 24)).sum(), "in 48", ((best[:, 3] >= 0) & (best[:, 3] < 48)).sum())
        else:
            for sure in (-1, 0, 0.5, 1, 1.5, 2, 3): line += f" | {sure}: {(best[:, 0] > sure).sum()} {((best[:, 0] > sure) & (best[:, 1] >= 0.9)).sum()} {((best[:, 0] > sure) & (best[:, 2] < 0.9)).sum() if not none.all() else ''}"
            print(line)
    file = pathlib.Path(a.network)
    numbers = np.fromfile(file, "<f4") if file.exists() else np.zeros(0, "<f4")
    ahead = FEATURES + FIRST_ROWS * (FEATURES + 1)
    whole = np.zeros(ahead + MIXED * SIDES + TOGETHER + SECOND_ROWS * (TOGETHER + 1), "<f4")
    if len(numbers) == len(whole): whole[:] = numbers
    if first: whole[:ahead] = model.numbers(0)
    else: whole[ahead:] = model.numbers(0)
    # The library must never be built with half a file.
    ready = file.with_suffix(".new")
    whole.tofile(ready)
    ready.replace(file)


def varied(job):
    """A real photo again: turned, mirrored, cut, seen from another side and in other light."""
    from PIL import Image, ImageOps
    number, name, path, corners, folder = job
    r = np.random.default_rng(70000 + number)
    image = ImageOps.exif_transpose(Image.open(path)).convert("RGB")
    image.thumbnail((900, 900), Image.BICUBIC)
    p = np.array(corners or [0.3, 0.3, 0.7, 0.3, 0.7, 0.7, 0.3, 0.7]).reshape(4, 2) * image.size
    for _ in range(int(r.choice([0, 0, 0, 1, 2, 3]))): p = np.stack([p[:, 1], image.width - p[:, 0]], 1); image = image.transpose(Image.ROTATE_90)
    if r.random() < 0.5: p[:, 0] = image.width - p[:, 0]; image = image.transpose(Image.FLIP_LEFT_RIGHT)
    width, height = image.size
    # The part of it that is seen, with corners that are moved a little. Only what was in the photo can be shown.
    part = r.uniform(0.8, 1, 2) if r.random() < 0.7 else np.ones(2)
    left, top = r.uniform(0, 1 - part[0]), r.uniform(0, 1 - part[1])
    q = np.array([(left, top), (left + part[0], top), (left + part[0], top + part[1]), (left, top + part[1])]) + r.uniform(0, 0.05, (4, 2)) * [(1, 1), (-1, 1), (-1, -1), (1, -1)]
    q = q * (width, height)
    scale = 640 / max(np.linalg.norm(q[1] - q[0]), np.linalg.norm(q[3] - q[0]))
    size = int(np.linalg.norm(q[1] - q[0]) * scale), int(np.linalg.norm(q[3] - q[0]) * scale)
    to = homography(q)
    at = np.c_[p, np.ones(4)] @ to.T
    p = at[:, :2] / at[:, 2:]
    back = np.linalg.inv(to) @ np.diag([1 / size[0], 1 / size[1], 1])
    image = image.transform(size, Image.PERSPECTIVE, (back / back[2, 2]).reshape(-1)[:8], Image.BICUBIC)
    picture = np.asarray(image, np.float32)
    picture = 255 * (picture / 255) ** r.uniform(0.7, 1.4) * r.uniform(0.75, 1.1) * (1 + r.uniform(-0.08, 0.08, 3))
    if r.random() < 0.3: picture = picture * lamp(r, size[1], size[0])
    if corners and (p.max(0) - p.min(0)).min() < 0.1 or p.max() > 1.35 or p.min() < -0.35: return ""
    (ax, ay), (bx, by) = p[1] - p[0], p[2] - p[1]
    if ax * by - ay * bx < 0: p = p[::-1]
    file = pathlib.Path(folder) / f"{number:05}.jpg"
    Image.fromarray(np.clip(picture + r.normal(0, r.uniform(0, 4), picture.shape), 0, 255).astype(np.uint8)).save(file, quality=int(r.integers(60, 95)))
    return f"{name}~{number}\t{file.as_posix()}\t" + (",".join(f"{c:.6f}" for c in p.reshape(-1)) if corners else "-") + "\n"


def vary(a):
    folder = pathlib.Path(a.folder)
    folder.mkdir(parents=True, exist_ok=True)
    lines = [line.rstrip("\n").split("\t") for line in open(a.list, encoding="utf8")][::a.each]
    jobs = [(i, name, path, None if corners == "-" else list(map(float, corners.split(","))), a.folder) for i, (name, path, corners) in enumerate(lines * a.times)]
    with multiprocessing.Pool(a.processes) as pool: made = pool.map(varied, jobs, 8)
    with open(folder.with_suffix(".tsv"), "w", encoding="utf8", newline="\n") as f: f.writelines(made)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(required=True)
    c = commands.add_parser("draw"); c.add_argument("folder"); c.add_argument("count", type=int); c.add_argument("--grounds"); c.add_argument("--plain", action="store_true"); c.add_argument("--start", type=int, default=0); c.add_argument("--processes", type=int, default=6); c.set_defaults(run=draw)
    c = commands.add_parser("vary"); c.add_argument("list"); c.add_argument("folder"); c.add_argument("times", type=int); c.add_argument("--each", type=int, default=1); c.add_argument("--processes", type=int, default=6); c.set_defaults(run=vary)
    for which, steps in (("first", 1500), ("second", 3000)):
        c = commands.add_parser(which); c.add_argument("network"); c.add_argument("files", nargs="+"); c.add_argument("--folds", type=int, default=4); c.add_argument("--steps", type=int, default=steps)
        c.add_argument("--batch", type=int, default=256); c.add_argument("--cut", type=float, default=1.0); c.add_argument("--margin", type=float, default=0.5); c.add_argument("--close", type=float, default=0.3); c.add_argument("--decay", type=float, default=0.02); c.add_argument("--seed", type=int, default=1)
        c.set_defaults(run=learn, which=which)
    a = parser.parse_args()
    a.run(a)
