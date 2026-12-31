"""Makes src/Kadr/Subject.bin, the small network that finds the subject of a photo for PhotoFit.Smart.

    python eng/train_subject.py prepare train2017/ annotations/ train2017 train.npz --photos 30000
    python eng/train_subject.py prepare val2017/ annotations/ val2017 val.npz
    python eng/train_subject.py train train.npz val.npz subject.pt
    python eng/train_subject.py export subject.pt src/Kadr/Subject.bin

Photos and annotations: https://cocodataset.org (2017). Needs torch, numpy and pillow. A quarter of an hour on an Apple M2, a few minutes on a graphics card.
The network learns from boxes around things and from the places of eyes, noses and ears; no photo is part of the result.
"""
import argparse, json, math, pathlib, struct, time
import numpy as np
import torch, torch.nn as nn, torch.nn.functional as F

SIDE, THINGS, FACES = 160, 24, 12 # longest side of the stored photos, most boxes and faces kept of each
LOOKED = 6912 # pixels the network sees: 96×72 of an ordinary photo, as in Subject.cs
PERSON, MIDDLE = 1.5, 0.02 # how much more a person counts than a thing of the same size; the preference for the middle, as in Subject.cs


def prepare(a):
    from PIL import Image
    read = lambda name: json.loads((pathlib.Path(a.annotations) / f"{name}_{a.part}.json").read_text())["annotations"]
    boxes, faces = {}, {}
    for x in read("instances"):
        if not x["iscrowd"]: boxes.setdefault(x["image_id"], []).append((x["category_id"] == 1, *x["bbox"], x["area"]))
    for x in read("person_keypoints"):
        seen = [(x["keypoints"][i * 3], x["keypoints"][i * 3 + 1]) for i in range(5) if x["keypoints"][i * 3 + 2] == 2]
        if x["iscrowd"] or len(seen) < 3: continue
        (left, top), (right, bottom) = np.min(seen, 0), np.max(seen, 0)
        reach = max(right - left, 4) * 0.75
        faces.setdefault(x["image_id"], []).append((True, (left + right) / 2 - reach, (top + bottom) / 2 - 1.2 * reach, 2 * reach, 2.4 * reach, x["area"]))
    ids = sorted(boxes)
    if a.photos: ids = sorted(np.random.default_rng(11).choice(ids, a.photos, replace=False))
    n = len(ids)
    d = dict(photos=np.zeros((n, SIDE, SIDE, 3), np.uint8), sizes=np.zeros((n, 2), np.int32), shapes=np.zeros(n, np.float32), boxes=np.zeros((n, THINGS + FACES, 4), np.float32), weights=np.zeros((n, THINGS + FACES), np.float32))
    for i, id in enumerate(ids):
        photo = Image.open(pathlib.Path(a.photos_folder) / f"{id:012}.jpg").convert("RGB")
        width, height = photo.size
        photo.thumbnail((SIDE, SIDE), Image.BICUBIC)
        d["photos"][i, :photo.height, :photo.width], d["sizes"][i], d["shapes"][i] = np.asarray(photo), photo.size, width / height
        for first, most, found in ((0, THINGS, boxes[id]), (THINGS, FACES, faces.get(id, []))):
            weighed = sorted(((math.sqrt(area / (width * height)) * (PERSON if person else 1), (x / width, y / height, (x + w) / width, (y + h) / height)) for person, x, y, w, h, area in found), reverse=True)[:most]
            for j, (weight, box) in enumerate(weighed): d["weights"][i, first + j], d["boxes"][i, first + j] = weight, box
    np.savez(a.to, **d)


class Block(nn.Module):
    """Every plane is filtered alone, and then all of them are mixed."""
    def __init__(self, planes, to, step=1):
        super().__init__()
        self.filter, self.even = nn.Conv2d(planes, planes, 3, step, 1, groups=planes, bias=False), nn.BatchNorm2d(planes)
        self.mix, self.even_mix = nn.Conv2d(planes, to, 1, bias=False), nn.BatchNorm2d(to)
        self.adds = step == 1 and planes == to

    def forward(self, x):
        y = F.relu(self.even_mix(self.mix(self.even(self.filter(x)))))
        return x + y if self.adds else y


class Network(nn.Module):
    """A weight above zero for every 4×4 pixels. The same steps as in Subject.cs."""
    def __init__(self, half, quarter, eighth, deep):
        super().__init__()
        self.shape = (half, quarter, eighth, deep)
        self.first, self.even = nn.Conv2d(3, half, 3, 2, 1, bias=False), nn.BatchNorm2d(half)
        self.halve, self.fine, self.halve_again = Block(half, quarter, 2), Block(quarter, quarter), Block(quarter, eighth, 2)
        self.place = nn.Conv2d(2, eighth, 1, bias=False)
        self.deep = nn.ModuleList([Block(eighth, eighth) for _ in range(deep)])
        self.whole, self.back, self.last, self.head = nn.Linear(eighth, eighth), nn.Conv2d(eighth, quarter, 1), Block(quarter, quarter), nn.Conv2d(quarter, 1, 1)

    def forward(self, x):
        fine = self.fine(self.halve(F.relu(self.even(self.first(x)))))
        y = self.halve_again(fine)
        h, w = y.shape[2:]
        far = lambda n: ((torch.arange(n, device=x.device, dtype=x.dtype) + 0.5) / n * 2 - 1) ** 2
        y = y + self.place(torch.stack([far(w)[None].expand(h, w), far(h)[:, None].expand(h, w)])[None])
        for i, block in enumerate(self.deep):
            y = block(y)
            if i == 0: y = y + self.whole(y.mean((2, 3)))[:, :, None, None]
        z = self.head(self.last(fine + F.interpolate(self.back(y), scale_factor=2, mode="nearest")))[:, 0]
        return 0.5 * (z + torch.sqrt(z * z + 1))


def looked(shape):
    return tuple(max(3, round(math.sqrt(LOOKED * s) / 8)) * 8 for s in (shape, 1 / shape))


def cut(photos, sizes, parts, width, height):
    """Parts of photos, given as shares of their sides, at one size. Not grid_sample, which returns wrong pixels on Apple graphics (torch 2.8)."""
    def along(x, begin, end, side, n, axis):
        at = torch.minimum((begin[:, None] + (torch.arange(n, device=x.device) + 0.5)[None] / n * (end - begin)[:, None]) * side[:, None], side[:, None] - 0.5).clamp(min=0.5) - 0.5
        low = at.floor()
        shape, full = [len(x), 1, 1, 1], list(x.shape)
        shape[axis] = full[axis] = n
        take = lambda i: x.gather(axis, i.view(shape).expand(full))
        rest = (at - low).view(shape)
        return take(low.long()) * (1 - rest) + take(torch.minimum(low.long() + 1, side[:, None].long() - 1)) * rest
    x = along(photos.permute(0, 3, 1, 2).float(), parts[:, 0], parts[:, 2], sizes[:, 0], 2 * width, 3)
    return F.avg_pool2d(along(x, parts[:, 1], parts[:, 3], sizes[:, 1], 2 * height, 2), 2)


def kept(boxes, axis, window, places):
    """What share of each box a window holds at each of its places from one edge to the other."""
    begin, end = boxes[:, None, :, axis], boxes[:, None, :, axis + 2]
    at = torch.linspace(0, 1 - window, places, device=boxes.device)[None, :, None]
    return ((torch.minimum(end, at + window) - torch.maximum(begin, at)) / (end - begin).clamp(1e-6, window)).clamp(0, 1)


def held(weights, axis, window, places):
    """What share of the network's weight a window holds at each of its places, less the preference for the middle."""
    sums = weights.sum(1 if axis == 0 else 2)
    sums = sums / sums.sum(1, keepdim=True)
    n, before = sums.shape[1], F.pad(sums.cumsum(1), (1, 0))
    def until(x):
        i = (x * n).floor().clamp(max=n - 1).long()
        return before[:, i] + (x * n - i) * sums[:, i]
    at = torch.linspace(0, 1 - window, places, device=weights.device)
    return until(at + window) - until(at) - MIDDLE * torch.linspace(-1, 1, places, device=weights.device) ** 2


@torch.no_grad()
def score(network, d, device, odd):
    """Photos cut to 1:1, 9:16 and 3:1: the share of all things kept, of the main thing, how often half of that is lost, and faces kept whole."""
    network.eval()
    groups, sums = {}, np.zeros(6)
    for i in range(odd, len(d["shapes"]), 2):
        if d["weights"][i, 0] > 0: groups.setdefault(looked(d["shapes"][i]), []).append(i)
    for (width, height), all in groups.items():
        for part in np.array_split(all, len(all) // 128 + 1):
            whole = torch.tensor([[0.0, 0, 1, 1]], device=device).expand(len(part), 4)
            weights = network((cut(torch.from_numpy(d["photos"][part]).to(device), torch.from_numpy(d["sizes"][part]).to(device).float(), whole, width, height) - 128) / 64).cpu()
            for row, i in enumerate(part):
                for shape in (1, 9 / 16, 3):
                    axis, window = (0, shape / d["shapes"][i]) if d["shapes"][i] > shape else (1, d["shapes"][i] / shape)
                    if window > 0.97: continue
                    share = kept(torch.from_numpy(d["boxes"][i:i + 1]), axis, window, 41)[0, int(held(weights[row:row + 1], axis, window, 41)[0].argmax())].numpy()
                    things, large = d["weights"][i, :THINGS], (d["weights"][i, THINGS:] > 0) & (d["boxes"][i, THINGS:, 3] - d["boxes"][i, THINGS:, 1] > 0.04)
                    sums += (things * share[:THINGS]).sum() / things.sum(), share[0], share[0] < 0.5, 1, (share[THINGS:][large] > 0.95).sum(), large.sum()
    network.train()
    return "things kept {:.2f}%, the main one {:.2f}%, half of it lost {:.2f}%, faces whole {:.2f}%".format(*100 * np.array([sums[0], sums[1], sums[2]]) / sums[3], 100 * sums[4] / sums[5])


def train(a):
    device = "cuda" if torch.cuda.is_available() else "mps" if torch.backends.mps.is_available() else "cpu"
    torch.manual_seed(1)
    random = np.random.default_rng(1)
    d, checked = ({k: v[k] for k in v.files} for v in (np.load(a.train), np.load(a.check)))
    network = Network(*a.planes, a.deep).to(device)
    best = torch.optim.AdamW(network.parameters(), a.rate, weight_decay=0.02)
    averaged = {k: v.detach().clone() for k, v in network.state_dict().items()}
    n, size = len(d["shapes"]), a.batch
    steps, began = a.epochs * n // size, time.time()
    print(sum(p.numel() for p in network.parameters()), "numbers,", steps, "steps on", device, flush=True)
    for step in range(steps):
        for group in best.param_groups: group["lr"] = a.rate * min(1, (step + 1) / 200) * (0.5 + 0.5 * math.cos(math.pi * step / steps)) + 1e-5
        # Parts of photos, all of one shape at a time.
        some = np.sort(random.choice(n, size, replace=False))
        shape = random.choice([4 / 3, 4 / 3, 3 / 2, 1, 3 / 4, 2 / 3, 16 / 9, 9 / 16, 2.5, 0.4])
        zoom = random.uniform(0.6, 1, size) ** 0.7
        w, h = np.minimum(1, shape / d["shapes"][some]) * zoom, np.minimum(1, d["shapes"][some] / shape) * zoom
        left, top = random.uniform(0, 1, size) * (1 - w), random.uniform(0, 1, size) * (1 - h)
        parts = torch.from_numpy(np.stack([left, top, left + w, top + h], 1).astype(np.float32)).to(device)
        width, height = looked(shape)
        x = cut(torch.from_numpy(d["photos"][some]).to(device), torch.from_numpy(d["sizes"][some]).to(device).float(), parts, width, height)
        boxes, weights = torch.from_numpy(d["boxes"][some]).to(device), torch.from_numpy(d["weights"][some]).to(device)
        corner, side = parts[:, None, [0, 1, 0, 1]], (parts[:, 2:] - parts[:, :2])[:, None, [0, 1, 0, 1]]
        moved = (boxes - corner) / side
        boxes = moved.clamp(0, 1)
        area = lambda b: (b[..., 2] - b[..., 0]).clamp(min=1e-6) * (b[..., 3] - b[..., 1]).clamp(min=1e-6)
        left_of_it = area(boxes) / area(moved)
        weights = weights * left_of_it.clamp(0, 1) ** 0.5 * (left_of_it > 0.15)
        if random.random() < 0.5: x, boxes = x.flip(3), torch.stack([1 - boxes[..., 2], boxes[..., 1], 1 - boxes[..., 0], boxes[..., 3]], 2)
        some_of = lambda low, high, planes: torch.from_numpy(random.uniform(low, high, (size, planes, 1, 1)).astype(np.float32)).to(device)
        x = (x - 128) / 64 * some_of(0.75, 1.25, 1) + some_of(-0.25, 0.25, 1) + some_of(-0.08, 0.08, 3)
        if random.random() < 0.1: x = x.mean(1, keepdim=True).expand(-1, 3, -1, -1)

        found = network(x)
        usable = (weights[:, :THINGS].sum(1) > 0.02).float()
        # First: the weight lies where the things are, each spread evenly over its box.
        spread = lambda begin, end, cells: (torch.minimum(end * cells, torch.arange(1, cells + 1, device=device)) - torch.maximum(begin * cells, torch.arange(cells, device=device))).clamp(0, 1)
        across, down = spread(boxes[..., 0:1], boxes[..., 2:3], width // 4), spread(boxes[..., 1:2], boxes[..., 3:4], height // 4)
        wanted = torch.einsum("bn,bnh,bnw->bhw", weights, down / (down.sum(2, keepdim=True) + 1e-6), across / (across.sum(2, keepdim=True) + 1e-6))
        wanted = wanted / (wanted.sum((1, 2), keepdim=True) + 1e-6)
        loss = -(wanted * torch.log(found / found.mean((1, 2), keepdim=True) + 1e-6)).sum((1, 2))
        # Second: a window put where it holds the most weight keeps as much of the things as one can.
        axis, window = int(random.integers(2)), float(random.uniform(0.3, 0.85))
        share = (kept(boxes, axis, window, 25) * weights[:, None]).sum(2) / (weights.sum(1)[:, None] + 1e-6)
        chosen = torch.softmax(held(found, axis, window, 25) * 25, 1)
        loss = ((loss + 2 * (share.max(1).values - (chosen * share).sum(1))) * usable).sum() / usable.sum()
        best.zero_grad()
        loss.backward()
        nn.utils.clip_grad_norm_(network.parameters(), 2)
        best.step()
        if step % 10 == 0:
            for k, v in network.state_dict().items(): averaged[k] = averaged[k].lerp(v.detach(), 0.05 if step > 200 else 1.0) if v.is_floating_point() else v.detach().clone()
        if (step + 1) % max(1, steps // 8) == 0 or step + 1 == steps:
            own = {k: v.clone() for k, v in network.state_dict().items()}
            network.load_state_dict(averaged)
            print(f"{step + 1}/{steps} {time.time() - began:.0f} s: {score(network, checked, device, 0)}", flush=True)
            if step + 1 == steps: print("on the other half:", score(network, checked, device, 1), flush=True)
            torch.save(dict(shape=network.shape, state=averaged), a.to)
            network.load_state_dict(own)


def export(a):
    """The layout is described at Load in Subject.cs. Normalising is folded into the strengths, and each becomes a signed byte with one scale for its plane."""
    saved = torch.load(a.model, map_location="cpu")
    s, file = {k: v.double().numpy() for k, v in saved["state"].items()}, bytearray(saved["shape"])
    def strengths(rows):
        for row in rows.reshape(len(rows), -1):
            scale = np.float32(max(np.abs(row).max(), 1e-9) / 127)
            file.extend(struct.pack("<f", scale) + np.clip(np.round(row / scale), -127, 127).astype(np.int8).tobytes())
    numbers = lambda values: file.extend(values.astype("<f4").tobytes())
    def even(name):
        by = s[name + ".weight"] / np.sqrt(s[name + ".running_var"] + 1e-5)
        return by, s[name + ".bias"] - s[name + ".running_mean"] * by
    def block(name):
        (by, plus), (by_mix, plus_mix), mix = even(name + ".even"), even(name + ".even_mix"), s[name + ".mix.weight"][:, :, 0, 0]
        strengths(s[name + ".filter.weight"] * by[:, None, None, None]), strengths(mix * by_mix[:, None]), numbers(plus_mix + by_mix * (mix @ plus))
    def mixing(name): strengths(s[name + ".weight"]), numbers(s[name + ".bias"])
    by, plus = even("even")
    strengths(s["first.weight"] * by[:, None, None, None]), numbers(plus)
    for name in ("halve", "fine", "halve_again"): block(name)
    strengths(s["place.weight"])
    for i in range(saved["shape"][3]): block(f"deep.{i}")
    for name in ("whole", "back"): mixing(name)
    block("last"), mixing("head")
    pathlib.Path(a.to).write_bytes(file)
    print(len(file), "bytes")


if __name__ == "__main__":
    all = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ways = all.add_subparsers(required=True)
    p = ways.add_parser("prepare"); p.set_defaults(run=prepare); p.add_argument("photos_folder"); p.add_argument("annotations"); p.add_argument("part"); p.add_argument("to"); p.add_argument("--photos", type=int)
    p = ways.add_parser("train"); p.set_defaults(run=train); p.add_argument("train"); p.add_argument("check"); p.add_argument("to"); p.add_argument("--planes", type=int, nargs=3, default=[12, 24, 40]); p.add_argument("--deep", type=int, default=3)
    p.add_argument("--epochs", type=int, default=24); p.add_argument("--batch", type=int, default=128); p.add_argument("--rate", type=float, default=4e-3)
    p = ways.add_parser("export"); p.set_defaults(run=export); p.add_argument("model"); p.add_argument("to")
    a = all.parse_args()
    a.run(a)
