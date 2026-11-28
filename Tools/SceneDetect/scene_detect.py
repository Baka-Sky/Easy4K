# -*- coding: utf-8 -*-
"""PySceneDetect 转场检测（Easy4K 补帧转场保护）。

用法：
  python scene_detect.py <video> <out.json> [start_frame] [end_frame] [threshold]

start/end 为 0 基帧号（end = -1 表示到结尾），只扫这一段，便于涡轮分段各自处理。
输出 JSON：{"fps": 23.976, "start": 0, "end": -1, "cuts": [12, 345, ...]}
cuts 是"新镜头第一帧"的 0 基帧号，例如 cuts 里出现 120 表示第 120 帧与第 119 帧之间是剪切点。
"""
import json
import sys

import cv2

from scenedetect.common import FrameTimecode
from scenedetect.detectors import ContentDetector


def main() -> int:
    if len(sys.argv) < 3:
        print("usage: scene_detect.py <video> <out.json> [start] [end] [threshold]", file=sys.stderr)
        return 2

    video = sys.argv[1]
    out = sys.argv[2]
    start = int(sys.argv[3]) if len(sys.argv) > 3 else 0
    end = int(sys.argv[4]) if len(sys.argv) > 4 else -1
    threshold = float(sys.argv[5]) if len(sys.argv) > 5 else 27.0

    cap = cv2.VideoCapture(video)
    if not cap.isOpened():
        print("cannot open video: %s" % video, file=sys.stderr)
        return 3

    fps = cap.get(cv2.CAP_PROP_FPS) or 24.0
    src_total = int(cap.get(cv2.CAP_PROP_FRAME_COUNT) or 0)
    # 有效范围：涡轮分段时只扫自己那段，进度按区间长度算
    range_total = src_total
    if end >= 0:
        range_total = max(1, end - start + 1)
    elif src_total > 0:
        range_total = max(1, src_total - start)
    if start > 0:
        cap.set(cv2.CAP_PROP_POS_FRAMES, start)

    detector = ContentDetector(threshold=threshold, min_scene_len=1)
    cuts = []
    i = start
    printed = 0
    # 进度行供 Easy4K 解析：EASY4K_PROGRESS <已处理帧数> <本段总帧数>
    print("EASY4K_PROGRESS 0 %d" % range_total, flush=True)
    while end < 0 or i <= end:
        ok, frame = cap.read()
        if not ok:
            break
        # ContentDetector 需要绝对时间码；按源视频帧率构造，保证切点帧号与拆帧编号一致
        try:
            found = detector.process_frame(FrameTimecode(i, fps), frame)
        except Exception:
            found = []
        for tc in found:
            cuts.append(int(getattr(tc, "frame_num", tc.get_frames())))
        i += 1
        done = i - start
        if done - printed >= 60:
            printed = done
            print("EASY4K_PROGRESS %d %d" % (min(done, range_total), range_total), flush=True)

    cap.release()
    cuts = sorted(set(c for c in cuts if c > start))
    with open(out, "w", encoding="utf-8") as f:
        json.dump({"fps": fps, "start": start, "end": end, "cuts": cuts}, f)
    print("EASY4K_PROGRESS %d %d" % (range_total, range_total), flush=True)
    print("scene cuts: %d" % len(cuts))
    return 0


if __name__ == "__main__":
    sys.exit(main())
