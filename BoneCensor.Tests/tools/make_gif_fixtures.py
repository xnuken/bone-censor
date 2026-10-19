# Regenerates Fixtures/*.gif and the frames Pillow decodes from them:
#   python3 tools/make_gif_fixtures.py Fixtures
import sys, json, random
from PIL import Image
out = sys.argv[1]
random.seed(7)

def frames_pattern(w, h, n, colours):
    pal = [(random.randrange(256), random.randrange(256), random.randrange(256)) for _ in range(colours)]
    fr = []
    for k in range(n):
        im = Image.new('RGB', (w, h))
        px = im.load()
        for y in range(h):
            for x in range(w):
                # blocky regions plus noise, so LZW sees both runs and chaos
                i = ((x // 4 + y // 3 + k * 5) * 7 + (random.randrange(3) if (x * y) % 5 == 0 else 0)) % colours
                px[x, y] = pal[i]
        fr.append(im)
    return fr

def save(name, frames, durations, **kw):
    frames[0].save(f'{out}/{name}', save_all=True, append_images=frames[1:], duration=durations, loop=0, **kw)
    im = Image.open(f'{out}/{name}')
    raw = b''
    delays = []
    for i in range(im.n_frames):
        im.seek(i)
        raw += im.convert('RGBA').tobytes()
        delays.append(im.info.get('duration', 0))
    open(f'{out}/{name}.rgba', 'wb').write(raw)
    json.dump({'width': im.width, 'height': im.height, 'frames': im.n_frames, 'delays': delays},
              open(f'{out}/{name}.json', 'w'))

save('flat.gif', frames_pattern(64, 48, 3, 200), [40, 80, 120], interlace=False, optimize=False)

# Later frames change only a corner: Pillow crops them to the change, so
# frames carry offsets and rely on the frame before.
base = Image.new('RGB', (16, 16), (200, 30, 30))
f1 = base.copy(); f1.paste((30, 30, 200), (10, 10, 14, 13))
f2 = f1.copy(); f2.paste((30, 200, 30), (0, 0, 3, 3))
save('partial.gif', [base, f1, f2], [100, 100, 100], disposal=1)
