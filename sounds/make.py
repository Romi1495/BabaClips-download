"""Makes the two short sounds BabaClips plays after the clip key. Only needed after changing one here.

    python sounds/make.py

They're computed from plain sine waves, so there's no licence to think about.
"""
import math
import struct
import wave
from pathlib import Path

HERE = Path(__file__).parent
RATE = 48000


def note(frequency, start, decay, overtones):
    """A struck note: a quick start, then it fades. Higher overtones fade faster, as on a real bar or bell."""
    def at(t):
        t -= start
        if t < 0: return 0
        attack = min(1, t / 0.006)  # starting at full volume would click
        return attack * sum(level * math.exp(-t * multiple ** 0.5 / decay) * math.sin(2 * math.pi * frequency * multiple * t)
                            for multiple, level in overtones)
    return at


def save(name, seconds, peak, notes):
    samples = [sum(n(i / RATE) for n in notes) for i in range(int(seconds * RATE))]
    fade = int(0.03 * RATE)
    for i in range(fade): samples[-1 - i] *= i / fade
    scale = peak * 32767 / max(map(abs, samples))
    with wave.open(str(HERE / name), "wb") as f:
        f.setnchannels(1)
        f.setsampwidth(2)
        f.setframerate(RATE)
        f.writeframes(b"".join(struct.pack("<h", round(s * scale)) for s in samples))


SOFT = (1, 1), (2, 0.18), (4, 0.10)
DULL = (1, 1), (2, 0.45), (3, 0.30)

# Up a fourth for saved. Lower, falling and longer for failed, so they can't be mistaken for each other mid-fight.
save("saved.wav", 0.45, 0.35, [note(783.99, 0, 0.09, SOFT), note(1046.50, 0.085, 0.12, SOFT)])
save("failed.wav", 0.75, 0.45, [note(329.63, 0, 0.12, DULL), note(233.08, 0.17, 0.20, DULL)])
