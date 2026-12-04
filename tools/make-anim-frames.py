#!/usr/bin/env python3
# Writes the animation encoder's input frame sets (RGBA PAM) for make-anim-testdata.sh:
#   make-anim-frames.py <photo.pam> <out dir>
# Each set is <out>/<set>/frameN.pam. Deterministic: no randomness beyond a fixed LCG.
import os
import sys


def read_pam(path):
    data = open(path, 'rb').read()
    pos = 0
    w = h = depth = 0
    while True:
        end = data.index(b'\n', pos)
        line = data[pos:end].decode('ascii')
        pos = end + 1
        if line == 'ENDHDR':
            break
        parts = line.split(' ')
        if parts[0] == 'WIDTH':
            w = int(parts[1])
        elif parts[0] == 'HEIGHT':
            h = int(parts[1])
        elif parts[0] == 'DEPTH':
            depth = int(parts[1])
    assert depth == 4
    return w, h, bytearray(data[pos:pos + w * h * 4])


class Image:
    def __init__(self, w, h, fill=(0, 0, 0, 0)):
        self.w, self.h = w, h
        self.px = bytearray(bytes(fill) * (w * h))

    def copy(self):
        c = Image(self.w, self.h)
        c.px = bytearray(self.px)
        return c

    def set(self, x, y, rgba):
        if 0 <= x < self.w and 0 <= y < self.h:
            i = (y * self.w + x) * 4
            self.px[i:i + 4] = bytes(rgba)

    def get(self, x, y):
        i = (y * self.w + x) * 4
        return tuple(self.px[i:i + 4])

    def rect(self, x0, y0, w, h, rgba):
        for y in range(y0, y0 + h):
            for x in range(x0, x0 + w):
                self.set(x, y, rgba)

    def circle(self, cx, cy, r, rgba):
        for y in range(cy - r, cy + r + 1):
            for x in range(cx - r, cx + r + 1):
                if (x - cx) ** 2 + (y - cy) ** 2 <= r * r:
                    self.set(x, y, rgba)

    def write(self, path):
        with open(path, 'wb') as f:
            f.write(b'P7\nWIDTH %d\nHEIGHT %d\nDEPTH 4\nMAXVAL 255\nTUPLTYPE RGB_ALPHA\nENDHDR\n' % (self.w, self.h))
            f.write(self.px)


def crop(src, sx, sy, w, h):
    sw, _, spx = src
    img = Image(w, h)
    for y in range(h):
        o = ((sy + y) * sw + sx) * 4
        img.px[y * w * 4:(y + 1) * w * 4] = spx[o:o + w * 4]
    return img


class Lcg:
    def __init__(self, seed):
        self.s = seed

    def next(self):
        self.s = (self.s * 1103515245 + 12345) & 0x7fffffff
        return self.s >> 16


def save(out, name, frames):
    d = os.path.join(out, name)
    os.makedirs(d, exist_ok=True)
    for i, f in enumerate(frames):
        f.write(os.path.join(d, 'frame%d.pam' % i))


def main():
    photo = read_pam(sys.argv[1])
    out = sys.argv[2]

    # sprite: a photo background with an opaque square moving over it, a still pair (frames 3 and 4 identical:
    # merged), and a half-transparent bar at the end.
    bg = crop(photo, 100, 80, 160, 112)
    frames = []
    for i in range(8):
        f = bg.copy()
        k = min(i, 3) if i <= 4 else i - 1
        f.rect(10 + k * 17, 8 + k * 11, 24, 24, (220, 40, 30, 255))
        if i >= 6:
            f.rect(20, 70, 100, 14, (20, 60, 200, 128))
        frames.append(f)
    save(out, 'sprite', frames)

    # alpha: transparent canvas, a moving opaque disc, a half-transparent box that appears and disappears.
    frames = []
    for i in range(7):
        f = Image(120, 90)
        f.circle(20 + i * 13, 30 + (i % 3) * 9, 12, (250, 200, 0, 255))
        if 2 <= i <= 4:
            f.rect(60, 50, 40, 28, (0, 120, 255, 90))
        frames.append(f)
    save(out, 'alpha', frames)

    # pan: a window sliding over the photo, so most of every frame changes (keyframe decisions).
    frames = [crop(photo, 40 + i * 6, 60 + i * 3, 96, 72) for i in range(12)]
    save(out, 'pan', frames)

    # noise: random pixels with a patch re-randomised each frame (lossy/lossless heuristics).
    rnd = Lcg(1234)
    base = Image(64, 48)
    for y in range(48):
        for x in range(64):
            base.set(x, y, (rnd.next() & 255, rnd.next() & 255, rnd.next() & 255, 255))
    frames = []
    cur = base
    for i in range(5):
        cur = cur.copy()
        for y in range(8 + i * 5, 20 + i * 5):
            for x in range(4 + i * 9, 24 + i * 9):
                cur.set(x, y, (rnd.next() & 255, rnd.next() & 255, rnd.next() & 255, 255))
        frames.append(cur)
    save(out, 'noise', frames)

    # grid: a few flat colours with moving bars (palette-friendly).
    frames = []
    for i in range(6):
        f = Image(48, 48, (255, 255, 255, 255))
        for y in range(0, 48, 8):
            f.rect(0, y, 48, 1, (0, 0, 0, 255))
        f.rect(i * 7, 0, 5, 48, (0, 160, 0, 255))
        f.rect(0, 40 - i * 6, 48, 4, (200, 0, 200, 255))
        frames.append(f)
    save(out, 'grid', frames)

    # fade: a photo crop whose colours drift by a few levels, plus one real change (similar-pixel detection,
    # FlattenSimilarBlocks).
    base = crop(photo, 200, 150, 96, 64)
    frames = []
    for i in range(6):
        f = base.copy()
        for y in range(64):
            for x in range(96):
                r, g, b, a = f.get(x, y)
                d = (i * (x + y)) % 5 - 2 if (x // 16 + y // 16 + i) % 2 else 0
                f.set(x, y, (min(255, max(0, r + d)), min(255, max(0, g - d)), min(255, max(0, b + d)), a))
        f.rect(70 - i * 9, 20, 10, 10, (255, 255, 255, 255))
        frames.append(f)
    save(out, 'fade', frames)

    # still: one opaque frame (becomes a still image).
    save(out, 'still', [crop(photo, 300, 20, 96, 64)])

    # still_alpha: one frame whose content doesn't fill the canvas (cropped first frame, then made a still).
    f = Image(80, 60)
    f.circle(45, 33, 15, (30, 200, 90, 255))
    f.rect(10, 8, 12, 9, (200, 30, 30, 160))
    save(out, 'still_alpha', [f])

    # photo: the full 512x384 photo with a square moving over it and a half-transparent bar (timing reference).
    full = crop(photo, 0, 0, photo[0], photo[1])
    frames = []
    for i in range(10):
        f = full.copy()
        f.rect(20 + i * 40, 30 + i * 25, 64, 64, (230, 60, 20, 255))
        f.rect(0, 300 - i * 12, 512, 10, (20, 20, 200, 140))
        frames.append(f)
    save(out, 'photo', frames)

    # same: four identical frames (merged; with long durations the merge is split at 2^24 ms).
    same = crop(photo, 10, 10, 64, 48)
    save(out, 'same', [same, same, same, same])


if __name__ == '__main__':
    main()
