"""Generate a textured stereo panorama with known signed disparities and a sustained cue."""
import argparse
import math
from pathlib import Path
import random
import shutil
import subprocess
import tempfile


def soft_texture(size, seed):
    rng = random.Random(seed)
    # Smooth variation over several spatial frequencies, with only a few levels
    # of local luminance contrast. All pixels and both eye offsets are procedural.
    waves = [(rng.randrange(3, 27), rng.randrange(-22, 23), rng.uniform(0, 2*math.pi)) for _ in range(9)]
    radians_per_pixel = 2 * math.pi / size
    return bytes(round(110 + 2.8 * sum(math.sin((kx*x + ky*y) * radians_per_pixel + phase)
                                      for kx, ky, phase in waves)) for y in range(size) for x in range(size))


def generate(output, layout, eye_size, encoder, projection, soft_surfaces=False):
    output.mkdir(parents=True, exist_ok=True)
    size = 768
    rng = random.Random(83507)
    if soft_surfaces:
        background, foreground = soft_texture(size, 43), soft_texture(size, 96)
    else:
        background, foreground = rng.randbytes(size * size), rng.randbytes(size * size)
    # Row zero is the top of the video. The default caption center is at about 58%.
    def eye(phase, sign):
        image = bytearray()
        for y in range(size):
            row = background[y*size:(y+1)*size]
            shift = sign * (0 if phase == 'copies' else 1)
            line = bytearray(row[-shift:] + row[:-shift]) if shift else bytearray(row)
            edge = (.545, .610) if projection == 'VR360' else (.574, .595)
            if phase == 'near' or phase == 'edge' and edge[0] * size < y < edge[1] * size:
                detail = foreground[y*size:(y+1)*size]
                near_shift = 18 if soft_surfaces else 8
                shift = sign * (near_shift // 2 if projection == 'VR360' else near_shift)
                near = detail[-shift:] + detail[:-shift]
                full_width = phase == 'near' or projection == 'VR360'
                start = 0 if full_width else int(.505 * size) + shift
                end = size if full_width else int(.65 * size) + shift
                line[start:end] = near[start:end]
            image.extend(line)
        if soft_surfaces and sign < 0:
            return image.translate(bytes(min(255, i+7) for i in range(256)))
        return image

    prefix = 'CaptionDepthSoft' if soft_surfaces else 'CaptionDepth'
    name = f'{prefix}.{projection}.{layout}.{eye_size}'
    with tempfile.TemporaryDirectory() as directory:
        work = Path(directory)
        for phase in ('far', 'edge', 'near', 'copies'):
            left, right = eye(phase, 1), eye(phase, -1)
            if layout == 'OU':
                width, height, data = size, size*2, left + right
            else:
                width, height = size*2, size
                data = b''.join(left[i:i+size]+right[i:i+size] for i in range(0, len(left), size))
            (work / (phase+'.pgm')).write_bytes(f'P5\n{width} {height}\n255\n'.encode() + data)
        stages = [('far', 8), ('near', .2), ('far', 3.8), ('edge', 9), ('near', 10), ('copies', 7), ('far', 7)]
        timeline = ''.join(f"file '{phase}.pgm'\nduration {seconds}\n" for phase, seconds in stages)
        (work/'timeline.txt').write_text(timeline + "file 'far.pgm'\n", encoding='ascii')
        eye_width = eye_size * (2 if projection == 'VR360' else 1)
        width, height = (eye_width*2, eye_size) if layout == 'SBS' else (eye_width, eye_size*2)
        # A small horizontal pan animates the fine texture in both eyes equally, including
        # between scene changes. The caption band and its signed stereo offsets stay intact.
        motion = "fps=30,pad=iw+8:ih:4:0,crop=iw-8:ih:4+4*sin(2*PI*t/0.9):0"
        subprocess.run([shutil.which('ffmpeg') or 'ffmpeg', '-v', 'error', '-y', '-f', 'concat',
                        '-i', 'timeline.txt', '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000',
                        '-vf', f'{motion},scale={width}:{height}:flags=bilinear,format=yuv420p',
                        '-t', '45', '-c:v', encoder, '-g', '30', '-b:v', '18M', '-c:a', 'aac', '-movflags', '+faststart',
                        str((output/(name+'.mp4')).resolve())], cwd=work, check=True)
    (output/(name+'.srt')).write_text('1\n00:00:00,000 --> 00:00:39,000\nStereo subtitle depth\n字幕区域深度测试\n\n'
                                      '2\n00:00:39,000 --> 00:00:45,000\nNext caption\n', encoding='utf-8')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, default=Path(__file__).resolve().parents[1]/'TestMedia'/'CaptionDepth')
    parser.add_argument('--layout', choices=['SBS', 'OU'], default='SBS')
    parser.add_argument('--projection', choices=['VR180', 'VR360'], default='VR180')
    parser.add_argument('--eye-size', type=int, choices=[1024, 2048, 3840], default=1024)
    parser.add_argument('--encoder', default='libx265')
    parser.add_argument('--soft-surfaces', action='store_true', help='Low contrast, eye exposure difference and large foreground disparity.')
    args = parser.parse_args()
    generate(args.output, args.layout, args.eye_size, args.encoder, args.projection, args.soft_surfaces)
