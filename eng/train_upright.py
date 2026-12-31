"""Makes src/Kadr/Documents/Upright.bin, the small network that tells upright text from text that is upside down.

    python eng/train_upright.py draw fonts/ text-1.npz --seed 1 --pieces 100000      (several times, with other seeds)
    python eng/train_upright.py draw fonts/ text-2.npz --seed 2 --pieces 100000 --without 0.5 --latin 0.5
    python eng/train_upright.py draw fonts/ check.npz --seed 99 --rare
    python eng/train_upright.py train upright.pt text-*.npz --check check.npz --seconds 1000
    python eng/train_upright.py export upright.pt src/Kadr/Documents/Upright.bin

Needs torch, numpy and pillow, and fonts with an open licence, for example from https://github.com/google/fonts, in three folders: `print` for ordinary ones, `hand` for those that look
like handwriting, and `other` for further scripts (Chinese, Arabic, Hindi and so on). All of the text is drawn here; no photo is used, and no font is part of
the result. `train` goes on from the file it writes, so it may be stopped and started again.
"""
import argparse, io, math, pathlib, random, struct, time, unicodedata
import numpy as np

TALL, WIDE = 24, 64 # of a piece, as in Upright.cs

WORDS = """
Faktura sprzedaży numer data wystawienia sprzedawca nabywca usługa ilość cena wartość podatek razem do zapłaty słownie złotych gotówka reszta paragon fiskalny dziękujemy za zakupy
prosimy zachować potwierdzenie żółty źdźbło gęś jaźń łódź świąteczny ćwierć książka piekarnia chleb masło ser mleko jabłka kawa herbata woda gazowana opłata umowa strony niniejszej
zobowiązuje się wykonać dzieło w terminie określonym przepisy kodeksu cywilnego oraz załącznik podpis upoważnionej osoby adres zamieszkania telefon ulica miasto kod pocztowy
the quick brown fox jumps over a lazy dog total amount due invoice receipt subtotal tax cash change thank you for shopping with us please come again order table server guest check
visa approved customer copy payment terms within thirty days of delivery and shall be subject to general conditions which are available on request from our office department manager
quality high large small coffee tea sandwich chicken salad burger fries soup of the day extra cheese bottle beer wine glass dessert apple pie service charge gratuity suggested tip
Rechnung Straße Betrag Mehrwertsteuer Gesamtsumme Bitte zahlen für Größe übrig Käse Brötchen vielen Dank Ihren Einkauf Geschäftsführer Lieferung zwischen höchstens
facture montant à régler merci de votre visite café crème déjeuner fenêtre où être garçon reçu quantité prix unitaire hors taxes échéance règlement après réception
cena celkem děkujeme příliš žluťoučký kůň úpěl ďábelské ódy účtenka zboží množství hotovost řízení zásobování příjemce splatnost
importe gracias por su compra señor año número teléfono dirección cantidad descripción pequeño corazón fecha vencimiento quantità prezzo totale grazie arrivederci città perché
összesen köszönjük fizetendő végösszeg készpénz árvíztűrő tükörfúrógép toplam tutar teşekkür ederiz müşteri ödeme şirket iyi günler ürün mulțumim să vă așteptăm preț bucăți
hóa đơn cảm ơn quý khách tổng cộng thành tiền số lượng ngày tháng năm địa chỉ điện thoại trường học tiếng việt đơn xin nghỉ học kính gửi giáo viên chủ nhiệm lớp được không
kwijt bedankt en tot ziens totaal bedrag korting winkel tack för ditt köp summa moms kvitto välkommen åter beløb dato længe øl smørrebrød rødgrød med fløde
""".split()
CYRILLIC = """
съешь ещё этих мягких французских булок да выпей чаю счёт фактура продавец покупатель итого к оплате наличными сдача спасибо за покупку кассир чек дата время адрес телефон улица город
договор стороны обязуются выполнить работы в срок настоящий условия подпись директор количество цена сумма налог товар хлеб молоко сыр кофе рахунок сплатити дякуємо гривень їжак ґанок підпис
""".split()
GREEK = """
απόδειξη λιανικής πώλησης σύνολο μετρητά ρέστα ευχαριστούμε πολύ ημερομηνία ώρα τιμή ποσότητα φόρος διεύθυνση τηλέφωνο οδός αριθμός πελάτης εταιρεία προϊόν ξεσκεπάζω την ψυχοφθόρα βδελυγμία
καφές ψωμί γάλα τυρί νερό κρασί σύμβαση υπογραφή όροι πληρωμής τράπεζα λογαριασμός
""".split()
OTHER = [(0x4E00, 0x7FFF), (0x3042, 0x3093), (0x30A2, 0x30F3), (0xAC00, 0xD7A0), (0x0627, 0x064A), (0x05D0, 0x05EA), (0x0E01, 0x0E2E), (0x0905, 0x0939), (0x0995, 0x09A8), (0x0A95, 0x0AA8), (0x10D0, 0x10F0), (0x0561, 0x0586)]
MIDDLE = str.maketrans("ijі", "ıyı") # small letters without the dot


def bare(text):
    """Letters without dots and accents, which stand apart and so do not count to the height of a piece."""
    return "".join(c for c in unicodedata.normalize("NFD", text) if not unicodedata.combining(c)).translate(MIDDLE)


def draw(a):
    from PIL import Image, ImageDraw, ImageFilter, ImageFont
    r, n = random.Random(a.seed), np.random.default_rng(a.seed)
    fonts = {kind: [(p, p.read_bytes()) for p in sorted((pathlib.Path(a.fonts) / kind).glob("*.ttf"))] for kind in ("print", "hand", "other")}
    fonts["print"] = [f for i, f in enumerate(fonts["print"]) if (i % 10 == 0) == a.rare]
    known = {}

    def shows(path, data, letters):
        """Whether the font has these letters. All that it lacks look the same."""
        if (path, letters) not in known:
            font = ImageFont.truetype(io.BytesIO(data), 40)
            shape = lambda c: (font.getbbox(c), bytes(font.getmask(c)))
            known[path, letters] = all(shape(c) != shape("\uffff") for c in letters)
        return known[path, letters]

    def opened(kind, size):
        path, data = r.choice(fonts[kind])
        font = ImageFont.truetype(io.BytesIO(data), size)
        def some(least, most, usual):
            if least >= 100 and most >= 600: return r.uniform(max(least, 300), min(most, 800)) # weight
            if least >= 50 and most <= 200: return r.uniform(max(least, 75), most) # width
            return usual
        try: font.set_variation_by_axes([some(x["minimum"], x["maximum"], x["default"]) for x in font.get_variation_axes()])
        except OSError: pass
        return path, data, font

    digits = lambda k: "".join(r.choice("0123456789") for _ in range(k))
    numbers = [lambda: f"{r.randint(0, 999)}{r.choice(',.')}{digits(2)}", lambda: digits(r.randint(1, 12)), lambda: f"{r.randint(1, 31):02}{r.choice('.-/')}{r.randint(1, 12):02}{r.choice('.-/')}20{digits(2)}",
        lambda: f"{digits(2)}:{digits(2)}", lambda: f"{digits(2)}-{digits(3)}", lambda: f"{r.randint(1, 23)}%", lambda: "$" + digits(2) + "." + digits(2), lambda: f"{r.randint(1, 9)} x", lambda: "#" + digits(4),
        lambda: "".join(r.choice("0123456789ABCDEFGHKLMNPRSTUVWXYZ") for _ in range(r.randint(4, 12)))]

    def line(words, case, share):
        out = []
        for _ in range(12):
            if r.random() < share: out.append(r.choice(numbers)()); continue
            word = r.choice(words)
            if r.random() < 0.3: # parts of two words, so that letters are learned and not words
                other = r.choice(words)
                word = word[:r.randint(1, len(word))] + other[r.randint(0, len(other) - 1):]
            word = {"upper": word.upper(), "title": word.capitalize()}.get(case, word)
            out.append(word + (r.choice(".,:;)!?") if r.random() < 0.1 else ""))
        return " ".join(out)

    pieces, right, done = np.zeros((a.pieces, TALL, WIDE), np.uint8), np.zeros(a.pieces, np.uint8), 0
    while done < a.pieces:
        chance = r.random()
        kind = "shapes" if r.random() < a.without else "print" if chance < a.latin else "hand" if chance < (1 + a.latin) / 2 else "other"
        aside = kind == "print" and r.random() < 0.05 # lines that were taken for columns
        size = math.exp(r.uniform(math.log(9), math.log(48))) # of the font, in pixels of the photo
        over = 3 if size < 16 else 2 if size < 30 else 1
        words = WORDS
        if kind != "shapes": path, data, font = opened(kind, max(8, round(size * over)))
        if kind == "print":
            other = r.random()
            if other < 0.12 and shows(path, data, "ждяй"): words = CYRILLIC
            elif other < 0.2 and shows(path, data, "ωψλά"): words = GREEK
            elif not shows(path, data, "ąłřộ"): words = [w for w in WORDS if w.isascii()]
        if kind == "other":
            some = [x for x in OTHER if shows(path, data, chr((x[0] + x[1]) // 2) + chr(x[0]))]
            if not some: continue
            begin, end = r.choice(some)
            words = ["".join(chr(r.randint(begin, end)) for _ in range(r.randint(2, 6))) for _ in range(30)]
        width, height = 330 if size < 25 else 480, int(min(260, size * 7))
        ink = Image.new("L", (width * over, height * over))
        pen, boxes = ImageDraw.Draw(ink), []
        if kind == "shapes":
            if r.random() < 0.6: # wood, cloth, leaves, walls
                cloud = sum(r.random() ** 2 * np.asarray(Image.fromarray(n.random((height // down + 3, width // across + 3), np.float32)).resize((width * over, height * over), Image.BICUBIC))
                            for across, down in ((r.choice([2, 4, 8, 16, 40]), r.choice([2, 4, 8, 16, 40])) for _ in range(3)))
                level, soft = np.quantile(cloud, r.uniform(0.4, 0.9)), r.uniform(0.02, 0.5) * np.ptp(cloud)
                ink = Image.fromarray(np.uint8(np.clip((cloud - level) / soft, 0, 1) * 255))
                pen = ImageDraw.Draw(ink)
            elif r.random() < 0.5: # dirt
                large = r.uniform(3, 14) * over
                for _ in range(int(width * height * over * over / large ** 2 * r.uniform(0.15, 1))):
                    x, y = r.uniform(0, width) * over, r.uniform(0, height) * over
                    pen.rectangle((x, y, x + r.uniform(0.1, 1) * large, y + r.uniform(0.1, 1) * large), fill=255)
            elif r.random() < 0.5: # lines of bars instead of words
                tall, y = r.uniform(5, 40) * over, 0
                again = [r.uniform(0.2, 2) for _ in range(r.randint(1, 5))] if r.random() < 0.5 else None # the same few over and over
                while y < height * over:
                    x, i = r.uniform(-1, 1) * tall, 0
                    while x < width * over:
                        wide = (again[i % len(again)] if again else r.uniform(0.3, 6)) * tall
                        i += 1
                        if r.random() < 0.9: pen.rectangle((x, y, x + wide, y + tall * r.choice([1, 1, 1, r.uniform(0.6, 1)])), fill=r.choice([255, 255, 160]))
                        x += wide + (0.25 if again else r.uniform(0.1, 0.8)) * tall
                    y += tall * r.uniform(1.3, 2.6)
            for _ in range(r.randint(0, 6) if ink.getbbox() else r.randint(8, 40)):
                x, y, w, h, way = r.uniform(0, width) * over, r.uniform(0, height) * over, r.uniform(1, 60) * over, r.uniform(1, 30) * over, r.random()
                if way < 0.25: pen.rectangle((x, y, x + w, y + h), fill=r.randint(90, 255) if r.random() < 0.5 else None, outline=255)
                elif way < 0.45: pen.ellipse((x, y, x + w, y + h), outline=255, fill=r.choice([None, 200]), width=r.randint(1, 3) * over)
                elif way < 0.7: pen.line([(x + r.uniform(-1, 1) * w, y + r.uniform(-1, 1) * h) for _ in range(r.randint(2, 6))], fill=255, width=r.randint(1, 4) * over)
                elif way < 0.85: # the bars of a price code
                    at = x
                    while at < x + 90 * over:
                        thick = r.randint(1, 4) * over
                        pen.rectangle((at, y, at + max(thick - 1, 0.5), y + 25 * over), fill=255)
                        at += thick + r.randint(1, 4) * over
                else: # a square code
                    cell = r.randint(2, 5) * over
                    for i in range(144):
                        if r.random() < 0.5: pen.rectangle((x + i % 12 * cell, y + i // 12 * cell, x + i % 12 * cell + cell - 1, y + i // 12 * cell + cell - 1), fill=255)
            for _ in range(40): # the pieces begin and end with ink, as those in a photo do
                h = r.uniform(8, 50)
                w = h * r.uniform(1.4, 3.8)
                x, y = r.uniform(0, width - w), r.uniform(0, max(1, height - h))
                box = ink.crop([round(v * over) for v in (x, y, x + w, y + h)]).point(lambda v: 255 * (v > 100)).getbbox()
                if box and box[2] - box[0] > 1.35 * (box[3] - box[1]): boxes.append((x + box[0] / over, y + box[1] / over, x + box[2] / over, y + box[3] / over))
        else:
            case, share, apart = r.choice(["lower", "lower", "title", "title", "upper", "upper"]), r.choice([0.1, 0.25, 0.6]), r.choice([0, 0, 0, 0.05, 0.12]) * size * over
            reach = {} # how far each letter goes: to the right, up and down
            pitch, y = size * over * r.uniform(1.0, 1.6), r.uniform(-0.5, 0.6) * size * over
            while y < height * over:
                if r.random() < 0.15: y += pitch; continue
                text, x = line(words, case if r.random() < 0.8 else r.choice(["lower", "upper", "title"]), share), r.uniform(-60, 40) * over
                for c in text:
                    if c not in reach: reach[c] = font.getlength(c), *font.getbbox(bare(c))[1::2]
                ends = [x, *(x + np.cumsum([reach[c][0] + apart for c in text])).tolist()]
                if apart:
                    for c, at in zip(text, ends): pen.text((at, y), c, 255, font)
                else: # letters may lie a little closer together than each alone would
                    pen.text((x, y), text, 255, font)
                    closer = font.getlength(text) / (ends[-1] - x)
                    ends = [x + (end - x) * closer for end in ends]
                if r.random() < 0.08: # a rule above or below
                    at = y + r.choice([-0.02, 1.02, 1.25]) * size * over
                    pen.line((0, at, width * over, at), 255, max(1, round(size * over * 0.05)))
                i = 0
                while i < len(text) - 1 and ends[i] < width * over:
                    if text[i] == " ": i += 1; continue
                    j, tall, wanted = i + 1, 0, r.uniform(1.4, 4) if r.random() < 0.3 else r.uniform(2.6, 3.8)
                    while j < len(text):
                        above, below = min(reach[c][1] for c in text[i:j + 1] if c != " "), max(reach[c][2] for c in text[i:j + 1] if c != " ")
                        if tall and ends[j + 1] - ends[i] > wanted * (below - above): break
                        tall, box = below - above, (ends[i], y + above, ends[j + 1], y + below)
                        j += 1
                    if tall and box[2] - box[0] > 1.35 * tall and box[0] > 0 and box[2] < width * over and box[1] > -2 and box[3] < height * over + 2: boxes.append(tuple(v / over for v in box))
                    i = j
                y += pitch
        if not boxes: continue
        # What the printer, the paper and the camera make of it.
        if r.random() < 0.25: ink = ink.filter(r.choice([ImageFilter.MinFilter(3), ImageFilter.MaxFilter(3)]))
        turn, cx, cy = math.radians(r.gauss(0, 1.2)), width / 2, height / 2
        cos, sin, lean = math.cos(turn), math.sin(turn), math.sin(turn) + r.gauss(0, 0.02)
        ink = ink.transform(ink.size, Image.AFFINE, (cos, lean, (cx - cx * cos - cy * lean) * over, -sin, cos, (cy + cx * sin - cy * cos) * over), Image.BILINEAR)
        if over > 1: ink = ink.resize((width, height), Image.BOX)
        soft = r.choice([0.3, 0.5, 0.7, 0.9, 1.2]) * r.uniform(0.7, 1.2) * max(1, size / 22)
        ink = np.asarray(ink.filter(ImageFilter.GaussianBlur(soft)), np.float32) / 255
        wave, long = r.uniform(0, 0.12) * size if r.random() < 0.4 else 0, r.uniform(150, 500)
        if wave: ink = ink[np.clip(np.arange(height)[:, None] + np.round(wave * np.sin(np.arange(width) / long * 6.3)).astype(int)[None], 0, height - 1), np.arange(width)[None]]
        rough = lambda cell: np.asarray(Image.fromarray(n.random((height // cell + 2, width // cell + 2), np.float32)).resize((width, height), Image.BICUBIC))
        if r.random() < 0.35: ink = ink * np.clip(r.uniform(0.6, 1.1) + (rough(r.choice([2, 3, 12, 40])) - 0.5) * r.uniform(0.5, 1.6), 0, 1)
        paper = r.uniform(70, 250) * (1 + (rough(100) - 0.5) * r.uniform(0, 0.5))
        if r.random() < 0.15: paper = paper * (1 - r.uniform(0.2, 0.5) * (np.arange(width) + np.arange(height)[:, None] * r.uniform(-1, 1) > r.uniform(0, width)))
        grey = np.clip(paper * (1 - ink * r.uniform(0.25, 0.9)) + n.normal(0, r.choice([0, 1.5, 4, 8]), (height, width)), 0, 255).astype(np.uint8)
        if r.random() < 0.7:
            file = io.BytesIO()
            Image.fromarray(grey).save(file, "JPEG", quality=r.randint(25, 92))
            grey = np.asarray(Image.open(file))
        if boxes:
            # Where the pieces have gone, not quite exactly, because in a photo they are not found exactly either.
            det, moved = cos * cos + sin * lean, []
            for x0, y0, x1, y1 in boxes:
                down = wave * math.sin((x0 + x1) / 2 / long * 6.3)
                ends = [(cx + (cos * (x - cx) - lean * (y - cy)) / det, cy + (sin * (x - cx) + cos * (y - cy)) / det - down) for x in (x0, x1) for y in (y0, y1)]
                (x0, y0), (x1, y1) = np.min(ends, 0), np.max(ends, 0)
                off = lambda: (y1 - y0) * (abs(r.gauss(0, 0.03)) if r.random() < 0.8 else r.uniform(-0.12, 0.3))
                moved.append((x0, y0 - off(), x1, y1 + off()))
            boxes = moved
        r.shuffle(boxes)
        if aside: grey, boxes = np.rot90(grey), [(x, y, x + 3 * h, y + h) for x, y, h in ((r.uniform(0, height * 0.6), r.uniform(0, width * 0.9), r.uniform(1, 3) * size) for _ in range(6))]
        made = bring(grey, np.array([b for b in boxes if b[3] - b[1] >= 6][:24]).reshape(-1, 4))[:a.pieces - done]
        pieces[done:done + len(made)], right[done:done + len(made)] = made, kind != "shapes" and not aside
        done += len(made)
    replace(a.to, lambda to: savez(to, pieces=pieces, right=right))
    print(done, "pieces,", int(right.sum()), "with a right way up")


def savez(path, **what):
    with path.open("wb") as file: np.savez(file, **what)


def replace(path, write):
    """Writes beside the file and puts it in its place when it is whole, so that nobody ever meets a half of one."""
    beside = pathlib.Path(f"{path}.part")
    write(beside)
    beside.replace(path)


def bring(grey, boxes):
    """Cuts pieces out of a picture and brings them to one size, with the same whole numbers as Bring in Upright.cs."""
    if len(boxes) == 0: return np.zeros((0, TALL, WIDE), np.uint8)
    grey, b = grey.astype(np.int64), np.round(boxes).astype(np.int64)
    step = ((b[:, 3] - b[:, 1]) * 4 << 16) // (3 * TALL)
    def places(begin, end, count, most):
        at = ((begin + end << 15) - (1 << 15))[:, None] + (np.arange(count * 2) * 2 + 1 - count * 2)[None] * (step >> 2)[:, None]
        at = np.clip(at, 0, most - 1 << 16)
        return at >> 16, at >> 8 & 255, np.minimum((at >> 16) + 1, most - 1)
    x, part, right = places(b[:, 0], b[:, 2], WIDE, grey.shape[1])
    y, down, lower = places(b[:, 1], b[:, 3], TALL, grey.shape[0])
    at = lambda y, x: grey[y[:, :, None], x[:, None, :]]
    part, down = part[:, None, :], down[:, :, None]
    all = ((at(y, x) * (256 - part) + at(y, right) * part) * (256 - down) + (at(lower, x) * (256 - part) + at(lower, right) * part) * down) >> 8
    all = all.reshape(len(b), TALL, 2, WIDE, 2).sum((2, 4)) >> 10
    ranks = np.sort(all.reshape(len(b), -1), 1)
    dark, light = ranks[:, TALL * WIDE // 50], ranks[:, TALL * WIDE * 4 // 5]
    return np.clip((light[:, None, None] - all) * ((255 << 8) // np.maximum(light - dark, 1))[:, None, None] >> 8, 0, 255).astype(np.uint8)


def network(planes):
    import torch, torch.nn as nn
    class Network(nn.Module):
        def __init__(self):
            super().__init__()
            layers, before, height = [], 1, TALL
            for to, step in planes:
                layers += [nn.Conv2d(before, to, 3, step, 1, bias=False), nn.BatchNorm2d(to), nn.ReLU()]
                before, height = to, height // step
            self.layers, self.last = nn.Sequential(*layers), nn.Linear(before * height, 1, bias=False)

        def forward(self, x):
            """How much more the pieces look upright than upside down."""
            y = self.last(self.layers(torch.cat([x, x.flip((2, 3))])).sum(3).flatten(1) / 8)[:, 0]
            return y[:len(x)] - y[len(x):]
    return Network()


def train(a):
    import torch, torch.nn.functional as F
    torch.set_num_threads(a.threads)
    saved = torch.load(a.model) if pathlib.Path(a.model).exists() else None
    planes = saved["planes"] if saved else [tuple(map(int, p.split("/"))) for p in a.planes.split(",")]
    net, step, seconds = network(planes), 0, 0
    best = torch.optim.AdamW(net.parameters(), a.rate, weight_decay=0.02)
    if saved: net.load_state_dict(saved["state"]); best.load_state_dict(saved["best"]); step, seconds = saved["step"], saved["seconds"]
    averaged = saved["averaged"] if saved else {k: v.detach().clone() for k, v in net.state_dict().items()}
    load = lambda files: [np.concatenate(x) for x in zip(*((d["pieces"], d["right"]) for d in map(np.load, files)))]
    (pieces, right), (checked, checked_right) = load(a.files), load(a.check)
    n, began, sums = np.random.default_rng(step), time.time(), []
    ready = lambda x: torch.from_numpy(x).float()[:, None] / 128
    while time.time() - began < a.most and seconds + time.time() - began < a.seconds:
        gone = (seconds + time.time() - began) / a.seconds
        for group in best.param_groups: group["lr"] = a.rate * min(1, (step + 1) / 200) * (0.5 + 0.5 * math.cos(math.pi * min(1, gone))) + 1e-5
        some = np.sort(n.integers(0, len(pieces), a.batch))
        up = torch.from_numpy(right[some]).float()
        z = net(ready(pieces[some]) * torch.from_numpy(n.uniform(0.7, 1.1, (a.batch, 1, 1, 1)).astype(np.float32)))
        # What has a right way up should be told, and of the rest the network should think nothing.
        loss = (F.binary_cross_entropy_with_logits(z, 0.5 + 0.49 * up, reduction="none") * (2 - up)).mean()
        best.zero_grad(); loss.backward(); best.step()
        step += 1
        sums.append(float(loss.detach()))
        for k, v in net.state_dict().items(): averaged[k] = averaged[k].lerp(v.detach(), 0.005 if step > 1000 else 0.05) if v.is_floating_point() else v.detach().clone()
    seconds += time.time() - began
    replace(a.model, lambda to: torch.save(dict(planes=planes, state=net.state_dict(), best=best.state_dict(), averaged=averaged, step=step, seconds=seconds), to))
    net.load_state_dict(averaged)
    net.eval()
    with torch.no_grad(): z = torch.cat([net(ready(x)) for x in np.array_split(checked, 40)]).numpy()
    up = checked_right == 1
    print(f"{sum(p.numel() for p in net.parameters())} numbers, {len(pieces)} pieces, step {step}, {seconds:.0f} s, loss {np.mean(sums):.4f}: "
          f"right {100 * (z[up] > 0).mean():.2f}%, surely wrong {100 * (z[up] < -2).mean():.2f}%, an opinion where there should be none {100 * (np.abs(z[~up]) > 2).mean():.2f}%", flush=True)


def export(a):
    """The layout is described at Load in Upright.cs. Normalising is folded into the strengths, and each becomes a signed byte with one scale for its plane."""
    import torch
    saved = torch.load(a.model)
    s, file = {k: v.double().numpy() for k, v in saved["averaged"].items()}, bytearray([len(saved["planes"])] + [v for p in saved["planes"] for v in p])
    def strengths(row):
        scale = np.float32(max(np.abs(row).max(), 1e-9) / 127)
        file.extend(struct.pack("<f", scale) + np.clip(np.round(row.ravel() / scale), -127, 127).astype(np.int8).tobytes())
    for i in range(len(saved["planes"])):
        by, even = s[f"layers.{i * 3}.weight"], f"layers.{i * 3 + 1}."
        scale = s[even + "weight"] / np.sqrt(s[even + "running_var"] + 1e-5)
        for plane in range(len(by)):
            strengths(by[plane] * scale[plane])
            file.extend(struct.pack("<f", s[even + "bias"][plane] - s[even + "running_mean"][plane] * scale[plane]))
    strengths(s["last.weight"][0] / 8)
    replace(a.to, lambda to: to.write_bytes(file))
    print(len(file), "bytes")


if __name__ == "__main__":
    asked = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ways = asked.add_subparsers(required=True)
    p = ways.add_parser("draw"); p.set_defaults(run=draw); p.add_argument("fonts"); p.add_argument("to"); p.add_argument("--seed", type=int, default=1); p.add_argument("--pieces", type=int, default=100_000)
    p.add_argument("--without", type=float, default=0.1, help="how many of the pictures have shapes and dirt instead of text")
    p.add_argument("--latin", type=float, default=0.8, help="how much of the text is in ordinary fonts; half of the rest looks like handwriting")
    p.add_argument("--rare", action="store_true", help="draw only with every tenth font, with which nothing is drawn otherwise")
    p = ways.add_parser("train"); p.set_defaults(run=train); p.add_argument("model"); p.add_argument("files", nargs="+"); p.add_argument("--check", nargs="+", required=True)
    p.add_argument("--planes", default="12/2,24/2,32/2,32/1", help="how many planes each layer makes, and its step"); p.add_argument("--seconds", type=float, default=1000, help="of learning in all")
    p.add_argument("--most", type=float, default=1e9, help="seconds at one go"); p.add_argument("--batch", type=int, default=256); p.add_argument("--rate", type=float, default=3e-3); p.add_argument("--threads", type=int, default=6)
    p = ways.add_parser("export"); p.set_defaults(run=export); p.add_argument("model"); p.add_argument("to")
    a = asked.parse_args()
    a.run(a)
