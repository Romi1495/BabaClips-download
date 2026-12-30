"""Makes games.txt.gz: which picture on Medal's site belongs to which game. Needs only Python.

    python icons/games.py

Run it before a release to add new games. It downloads Medal's public list of games, about 170 MB.
Only names and addresses go into BabaClips, no pictures. See src/GameIcons.cs.
"""
import gzip, json, pathlib, unicodedata, urllib.request

SITE = 'https://cdn.medal.tv/'
LEAST = 100  # clips on Medal. Below that are mostly games nobody records.

# Names Medal gave a folder before it renamed the game.
ALSO = {
    'Hearthstone Heroes of Warcraft': 'Hearthstone',
    'Aim Lab': 'Aimlabs',
    'Gremlins Inc': 'Gremlins, Inc.',
    'Tom Clancys Rainbow Six Siege': 'Rainbow Six Siege',
}


def key(name):
    """The same as GameIcons.Key: only letters and digits, because folder names lack the rest."""
    return ''.join(c for c in name.lower() if unicodedata.category(c)[0] == 'L' or unicodedata.category(c) == 'Nd')


request = urllib.request.Request('https://medal.tv/api/categories', headers={'User-Agent': 'Mozilla/5.0 (compatible; clip-importer)'})
with urllib.request.urlopen(request) as reply:
    games = [g for g in json.load(reply) if g.get('isGame')]

clips = lambda g: g.get('publishedClipCount') or 0
needed = {key(name) for name in ALSO.values()}
found = {}
# The game with the most clips gets a name that several have, and a game's own name goes before its other one.
for field in 'categoryName', 'alternativeName':
    for game in sorted(games, key=clips, reverse=True):
        name = key(game.get(field) or '')
        picture = game.get('icon') or game.get('categoryThumbnail') or ''  # some only have their cover
        if name and picture.startswith(SITE) and not any(c.isspace() for c in picture) and (clips(game) >= LEAST or name in needed):
            found.setdefault(name, picture[len(SITE):])
for name, medal in ALSO.items():
    found.setdefault(key(name), found[key(medal)])

text = ''.join(f'{name} {picture}\n' for name, picture in sorted(found.items()))
target = pathlib.Path(__file__).with_name('games.txt.gz')
target.write_bytes(gzip.compress(text.encode(), 9, mtime=0))
print(f'{len(found)} names, {target.stat().st_size // 1024} KB')
