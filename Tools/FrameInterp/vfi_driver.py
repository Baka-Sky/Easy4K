# -*- coding: utf-8 -*-
"""
Easy4K 补帧驱动（PyTorch 轨）

ncnn + PyTorch 双轨里的 PyTorch 那一轨：跑 ncnn/Vulkan 覆盖不到的模型。
本文件是所有这些模型的唯一入口，输入/输出都是帧目录，输出沿用
rife-ncnn-vulkan 的 %08d.png 命名，便于直接替换现有补帧引擎。

模型清单（--model 的取值）：

DRBA 族（三帧 DRBA 路径，动漫保原节奏）   routineLife1/DRBA
    drba_rife           DRBA + RIFE 4.26 heavy（快）
    drba_gmfss          DRBA + GMFSS_Fortuna
    drba_gmfss_union    DRBA + GMFSS_Fortuna_union

RIFE 族（PyTorch 版，逐版本独立 IFNet）   hzwer/Practical-RIFE
    rife_426            RIFE 4.26 官方
    rife_425            RIFE 4.25 官方（上游默认推荐）
    rife_418            RIFE 4.18（双向动态光流，实拍强）
    rife_426_heavy      RIFE 4.26 heavy（社区增强，不叠加 DRBA）

GMFSS 族（动漫，慢速超高质量）            98mxr / hyw-dev
    gmfss_fortuna       GMFSS_Fortuna
    gmfss_fortuna_union GMFSS_Fortuna_union
    gmfss_basic         GMFSS 初代

GIMM-VFI 族（实拍/动漫通用）              GSeanCDAT/GIMM-VFI
    gimm_r_p / gimm_f_p / gimm_r / gimm_f
        R = RAFT 光流主干，F = FlowFormer 光流主干，_p = 带 LPIPS 感知增强

用法：
    python vfi_driver.py --model gmfss_fortuna --input <帧目录> --output <帧目录> --mult 2
    python vfi_driver.py --model gimm_f_p --input <帧目录> --output <帧目录> --frames 360
"""
import argparse
import functools
import importlib
import os
import re
import sys
import time

import cv2
import numpy as np
import torch

HERE = os.path.dirname(os.path.abspath(__file__))
DEVICE = torch.device("cuda" if torch.cuda.is_available() else "cpu")

DRBA_SRC = os.path.join(HERE, "DRBA", "src")
PRACTICAL_RIFE = os.path.join(HERE, "PracticalRIFE")
GMFSS_SRC = os.path.join(HERE, "GMFSS", "src")
GIMM_SRC = os.path.join(HERE, "GIMM-VFI", "src")   # 仓库根（放 configs / pretrained_ckpt）
GIMM_PKG = os.path.join(GIMM_SRC, "src")           # 真正的 Python 包根（models / utils 在这里）

# DRBA/GMFSS 的 softmax-splatting 用 cupy RawKernel 现场编译 CUDA 源码，需要 CUDA 头文件和 nvrtc。
# 目标机没有装 CUDA Toolkit，所以用 pip 的 nvidia-* 包（cupy-cuda12x[ctk]）自带的头和 DLL。
_NV = os.path.join(os.path.dirname(sys.executable), "Lib", "site-packages", "nvidia")
if os.path.isdir(os.path.join(_NV, "cuda_runtime", "include")):
    os.environ.setdefault("CUDA_HOME", os.path.join(_NV, "cuda_runtime"))
    os.environ.setdefault("CUDA_PATH", os.path.join(_NV, "cuda_runtime"))
    _extra = [os.path.join(_NV, "cuda_runtime", "bin"), os.path.join(_NV, "cuda_nvrtc", "bin")]
    os.environ["PATH"] = os.pathsep.join([p for p in _extra if os.path.isdir(p)] + [os.environ.get("PATH", "")])

# ===================== 模型注册表 =====================
# key -> (加载器类型, 加载器参数)
MODELS = {
    # ---- DRBA 族（走三帧 DRBA 路径）----
    "drba_rife":           ("drba_rife", {}),
    "drba_gmfss":          ("drba_gmfss", {}),
    "drba_gmfss_union":    ("drba_gmfss_union", {}),
    # ---- RIFE 族（PyTorch 官方，每版一个 train_log 包）----
    "rife_426":            ("rife_torch", {"tl": "train_log_426"}),
    "rife_425":            ("rife_torch", {"tl": "train_log_425"}),
    "rife_418":            ("rife_torch", {"tl": "train_log_418"}),
    "rife_426_heavy":      ("drba_rife", {}),   # 复用 DRBA 的 heavy 权重，但走普通两帧路径
    # ---- GMFSS 族 ----
    "gmfss_fortuna":       ("drba_gmfss", {}),
    "gmfss_fortuna_union": ("drba_gmfss_union", {}),
    "gmfss_basic":         ("gmfss_basic", {}),
    # ---- GIMM-VFI 族 ----
    "gimm_r_p":            ("gimm", {"ckpt": "gimmvfi_r_arb_lpips.pt", "cfg": "gimmvfi_r_arb.yaml"}),
    "gimm_f_p":            ("gimm", {"ckpt": "gimmvfi_f_arb_lpips.pt", "cfg": "gimmvfi_f_arb.yaml"}),
    "gimm_r":              ("gimm", {"ckpt": "gimmvfi_r_arb.pt",       "cfg": "gimmvfi_r_arb.yaml"}),
    "gimm_f":              ("gimm", {"ckpt": "gimmvfi_f_arb.pt",       "cfg": "gimmvfi_f_arb.yaml"}),
}

# 只有这三个键跑 DRBA 的三帧路径；gmfss_* / rife_426_heavy 用同一批权重但走常规两帧插值
DRBA_KEYS = {"drba_rife", "drba_gmfss", "drba_gmfss_union"}

EXT_OK = {".png", ".jpg", ".jpeg", ".bmp", ".webp"}


def ensure_path(p):
    if p not in sys.path:
        sys.path.insert(0, p)


# ===================== 各模型的适配器 =====================
# 统一契约：inference_ts(I0, I1, ts) -> [tensor(1,3,H,W) in 0..1 RGB]
#           inference_ts_drba(I0, I1, I2, ts, reuse, linear) -> ([...], reuse)


class PracticalRifeAdapter:
    """hzwer/Practical-RIFE 的 RIFE_HDv3，一个版本一个 train_log_<ver> 包。"""

    pad_size = 64

    def __init__(self, tl_name, scale):
        ensure_path(PRACTICAL_RIFE)
        mod = importlib.import_module(tl_name + ".RIFE_HDv3")
        self.model = mod.Model()
        self.model.load_model(os.path.join(PRACTICAL_RIFE, tl_name), -1)
        self.model.eval()
        self.model.device()
        self.scale = scale

    @torch.inference_mode()
    def inference_ts(self, I0, I1, ts):
        out = []
        for t in ts:
            if t <= 0:
                out.append(I0)
            elif t >= 1:
                out.append(I1)
            else:
                out.append(self.model.inference(I0, I1, float(t), self.scale))
        return out


class GmfssBasicAdapter:
    """hyw-dev/GMFSS 初代（gmflow.pth + fusionnet.pkl + metric.pkl）。
    上游 inference 直接吐 uint8 的 numpy 图，这里转回 (1,3,H,W) 的 float 张量统一处理。"""

    pad_size = 64

    def __init__(self, scale):
        ensure_path(GMFSS_SRC)
        from model.GMFSS import Model
        self.model = Model()
        # 上游 load_model 里 `torch.load(...)` 没带 map_location，在没装 CUDA 的机器上会直接抛
        # "Attempting to deserialize object on a CUDA device"。这里临时给 torch.load 补上默认 map_location，
        # 加载完立刻还原，避免影响别处。
        _orig_load = torch.load

        def _load_with_cpu_default(*a, **kw):
            kw.setdefault("map_location", DEVICE)
            return _orig_load(*a, **kw)

        torch.load = _load_with_cpu_default
        try:
            self.model.load_model(os.path.join(GMFSS_SRC, "weights"), -1)
        finally:
            torch.load = _orig_load
        self.model.eval()
        self.model.device(DEVICE)
        self.scale = scale

    @torch.inference_mode()
    def inference_ts(self, I0, I1, ts):
        outs = self.model.inference(I0, I1, [float(t) for t in ts], self.scale, False)
        out = []
        for t, a in zip(ts, outs):
            if t <= 0:
                out.append(I0)
            elif t >= 1:
                out.append(I1)
            else:
                x = torch.from_numpy(np.ascontiguousarray(a)).permute(2, 0, 1)[None]
                out.append(x.float().div_(255.0).to(DEVICE))
        return out


class GIMM:
    """GIMM-VFI（RAFT / FlowFormer 两种光流主干，_p 为 LPIPS 感知增强版）。
    上游是「两帧 + 任意时间点」的连续运动建模，天然支持步进插值。"""

    pad_size = 32

    def __init__(self, device, ckpt_name, cfg_name, scale):
        if not os.path.isdir(GIMM_SRC):
            raise RuntimeError(f"缺少 GIMM-VFI 源码目录：{GIMM_SRC}")
        ckpt = os.path.join(GIMM_SRC, "pretrained_ckpt", ckpt_name)
        cfg = os.path.join(GIMM_SRC, "configs", "gimmvfi", cfg_name)
        if not os.path.isfile(ckpt):
            raise RuntimeError(f"缺少 GIMM-VFI 权重：{ckpt}")
        if not os.path.isfile(cfg):
            raise RuntimeError(f"缺少 GIMM-VFI 配置：{cfg}")
        ensure_path(GIMM_PKG)
        self.ds_factor = float(scale)

        cwd = os.getcwd()
        os.chdir(GIMM_SRC)          # 配置里有相对路径，必须在源码目录下解析
        try:
            from types import SimpleNamespace

            from models import create_model
            from utils.setup import single_setup
            from utils.utils import set_seed

            # 走上游的配置装载：裸 yaml 不含 fwarp_type 等默认键，需要 config_setup 用
            # dataclass 结构化配置补默认值，才能 create_model。
            ns = SimpleNamespace(eval=True, model_config=cfg, result_path=GIMM_SRC,
                                 load_path=ckpt, postfix="", seed=0, resume=False)
            set_seed(ns.seed)
            config = single_setup(ns, [])
            model, _ = create_model(config.arch)
            state = torch.load(ckpt, map_location="cpu")
            if isinstance(state, dict) and "state_dict" in state:
                state = state["state_dict"]
            # 非严格加载：上游 checkpoint 偶尔多带/少带几项。但一旦有缺失就说明权重对不上模型，
            # 输出会很可能是垃圾，所以这里必须报出来，不能静默吞掉。
            res = model.load_state_dict(state, strict=False)
            if res.missing_keys or res.unexpected_keys:
                log(f"权重与模型不完全匹配：缺 {len(res.missing_keys)} 项 / 多 {len(res.unexpected_keys)} 项"
                    + f"（缺：{res.missing_keys[:5]}）")
            self.model = model.to(device).eval()
        finally:
            os.chdir(cwd)

    @torch.inference_mode()
    def inference_ts(self, I0, I1, ts):
        from utils.utils import InputPadder

        outs = []
        for t in ts:
            padder = InputPadder(I0.shape, self.pad_size)
            a, b = padder.pad(I0, I1)
            xs = torch.cat((a.unsqueeze(2), b.unsqueeze(2)), dim=2)
            coord = [(self.model.sample_coord_input(xs.shape[0], xs.shape[-2:], [float(t)],
                                                    device=xs.device, upsample_ratio=self.ds_factor), None)]
            step = [float(t) * torch.ones(xs.shape[0]).to(xs.device).to(torch.float)]
            pred = self.model(xs, coord, t=step, ds_factor=self.ds_factor)
            y = padder.unpad(pred["imgt_pred"][0])
            outs.append(y if y.dim() == 4 else y[None])
        return outs


def load_model(key, scale):
    kind, params = MODELS[key]

    if kind in ("drba_rife", "drba_gmfss", "drba_gmfss_union"):
        # 模型源码内部用 `from models.xxx import` 的绝对包名，所以要把 DRBA/src 加进搜索路径
        ensure_path(DRBA_SRC)
        if kind == "drba_rife":
            from models.rife import RIFE
            w = os.path.join(DRBA_SRC, "weights", "train_log_rife_426_heavy")
            if not os.path.isdir(w):
                raise RuntimeError(f"缺少权重目录：{w}")
            return RIFE(weights=w, scale=scale, device=DEVICE)
        if kind == "drba_gmfss":
            from models.gmfss import GMFSS
            w = os.path.join(DRBA_SRC, "weights", "train_log_gmfss")
            if not os.path.isdir(w):
                raise RuntimeError(f"缺少权重目录：{w}")
            return GMFSS(weights=w, scale=scale, device=DEVICE)
        from models.gmfss_union import GMFSS_UNION
        w = os.path.join(DRBA_SRC, "weights", "train_log_gmfss_union")
        if not os.path.isdir(w):
            raise RuntimeError(f"缺少权重目录：{w}")
        return GMFSS_UNION(weights=w, scale=scale, device=DEVICE)

    if kind == "rife_torch":
        return PracticalRifeAdapter(params["tl"], scale)

    if kind == "gmfss_basic":
        return GmfssBasicAdapter(scale)

    if kind == "gimm":
        return GIMM(DEVICE, params["ckpt"], params["cfg"], scale)

    raise RuntimeError(f"未知模型：{key}")


# ===================== 帧目录读写 =====================

def log(m):
    print(f"[VFI] {m}", flush=True)


def list_frames(d):
    """按文件名里的数字排序（00000001.png 这类）"""
    files = [f for f in os.listdir(d) if os.path.splitext(f)[1].lower() in EXT_OK]

    def key(f):
        nums = re.findall(r"\d+", os.path.splitext(f)[0])
        return (int(nums[-1]) if nums else 0, f)

    return [os.path.join(d, f) for f in sorted(files, key=key)]


def _gauss_window(size, sigma, device):
    coords = torch.arange(size, dtype=torch.float32, device=device) - size // 2
    g = torch.exp(-(coords ** 2) / (2 * sigma ** 2))
    return (g / g.sum()).unsqueeze(0)


def ssim_matlab(img1, img2, window_size=11, size_average=True):
    """RIFE/DRBA 那套 ssim_matlab 的自包含实现。
    不引 DRBA 的 models 包是因为 GIMM-VFI 也有个同名 models 包，两个都在 sys.path 里会打架。"""
    if img1.dim() == 4 and img1.size(1) == 3:
        img1 = img1.mean(dim=1, keepdim=True)
        img2 = img2.mean(dim=1, keepdim=True)
    ch = img1.size(1)
    g = _gauss_window(window_size, 1.5, img1.device)
    window = (g.t() @ g).expand(ch, 1, window_size, window_size).contiguous()
    mu1 = torch.nn.functional.conv2d(img1, window, padding=0, groups=ch)
    mu2 = torch.nn.functional.conv2d(img2, window, padding=0, groups=ch)
    mu1_sq, mu2_sq, mu1_mu2 = mu1 ** 2, mu2 ** 2, mu1 * mu2
    s1 = torch.nn.functional.conv2d(img1 * img1, window, padding=0, groups=ch) - mu1_sq
    s2 = torch.nn.functional.conv2d(img2 * img2, window, padding=0, groups=ch) - mu2_sq
    s12 = torch.nn.functional.conv2d(img1 * img2, window, padding=0, groups=ch) - mu1_mu2
    c1, c2 = 0.01 ** 2, 0.03 ** 2
    m = ((2 * mu1_mu2 + c1) * (2 * s12 + c2)) / ((mu1_sq + mu2_sq + c1) * (s1 + s2 + c2))
    return m.mean() if size_average else m


def check_scene(x1, x2, scdet_threshold=0.3):
    x1 = torch.nn.functional.interpolate(x1, (32, 32), mode="bilinear", align_corners=False)
    x2 = torch.nn.functional.interpolate(x2, (32, 32), mode="bilinear", align_corners=False)
    return ssim_matlab(x1, x2) < scdet_threshold


def imread(path):
    """cv2.imread 不支持非 ASCII 路径，改走 imdecode"""
    data = np.fromfile(path, dtype=np.uint8)
    img = cv2.imdecode(data, cv2.IMREAD_COLOR)
    if img is None:
        raise RuntimeError(f"读不到帧：{path}")
    return img


def imwrite(path, img):
    ext = os.path.splitext(path)[1] or ".png"
    ok, buf = cv2.imencode(ext, img)
    if not ok:
        raise RuntimeError(f"编码失败：{path}")
    buf.tofile(path)


# ===================== CLI =====================

def parse_args():
    p = argparse.ArgumentParser(description="Easy4K PyTorch 轨补帧驱动")
    p.add_argument("--model", required=True, choices=sorted(MODELS))
    p.add_argument("--input", required=False, default="", help="输入帧目录（--compile-only 时可省略）")
    p.add_argument("--output", required=False, default="", help="输出帧目录（--compile-only 时可省略）")
    p.add_argument("--mult", type=int, default=2, help="补帧倍率（与 --frames 二选一）")
    p.add_argument("--frames", type=int, default=0, help="目标总帧数；给定时优先于 --mult")
    p.add_argument("--scale", type=float, default=1.0, help="光流缩放，1080P 用 1.0，4K 用 0.5")
    p.add_argument("--scdet", action="store_true", help="开启场景切换检测（切镜处不插帧）")
    p.add_argument("--scdet-threshold", type=float, default=0.3)
    p.add_argument("--no-drba", action="store_true", help="DRBA 族退回普通两帧插值")
    p.add_argument("--threads", type=int, default=0, help="CPU 线程数（对应界面「处理线程」；0 = 不限）")
    p.add_argument("--fp16", action="store_true", help="半精度推理以降低显存占用（对应「降低部分画质」）")
    p.add_argument("--tensorrt", action="store_true", help="用 torch-tensorrt 编译模型加速（缺少组件或编译失败直接报错）")
    p.add_argument("--compile-only", action="store_true", help="只做 TensorRT 编译验证，不处理帧（流水线第一步）")
    return p.parse_args()


def apply_threads(n):
    """把界面上的「处理线程」真正落到这条轨上：torch 与 OpenCV 的 CPU 线程数。
    推理本身在 GPU，但 PNG 解码/编码、光流缩放、numpy 后处理都在 CPU 上，线程数对整体吞吐是有影响的。"""
    if n <= 0:
        return
    torch.set_num_threads(n)
    try:
        cv2.setNumThreads(n)
    except Exception:
        pass


def wrap_fp16(model):
    """给模型的推理入口套一层 autocast（半精度省显存，对应「降低部分画质以降低显存占用」）。
    上游个别模型（GMFSS/DRBA 的 cupy splatting）在半精度下会抛错，这里捕获后当场退回 FP32 重跑这一次调用，
    保证「降低画质」最多是白开、绝不会把任务跑挂。"""
    for name in ("inference_ts", "inference_ts_drba"):
        orig = getattr(model, name, None)
        if orig is None:
            continue

        def make(original):
            @functools.wraps(original)
            def wrapper(*args, **kwargs):
                try:
                    with torch.autocast("cuda", dtype=torch.float16):
                        return original(*args, **kwargs)
                except Exception as exc:
                    log(f"FP16 推理失败，本次回退 FP32：{exc}")
                    return original(*args, **kwargs)

            return wrapper

        setattr(model, name, make(orig))
    return model


def compile_tensorrt(adapter):
    """用 torch-tensorrt 编译适配器里的 nn.Module；缺少组件或编译失败直接抛错（流水线第一步，失败即停止）。"""
    log("进度 5%：检查 torch-tensorrt")
    try:
        import torch_tensorrt  # noqa: F401
    except Exception as e:
        raise RuntimeError(f"未安装 torch-tensorrt：{e!r}")

    # 适配器本身不是 nn.Module（例如 Practical-RIFE 的 Model 只是包装类），
    # 真正的网络在 adapter.model.flownet 这类二级属性上，因此按两层查找。
    modules = []  # (owner, attr, module, 显示名)
    for name, obj in vars(adapter).items():
        if isinstance(obj, torch.nn.Module):
            modules.append((adapter, name, obj, name))
        elif hasattr(obj, "__dict__") and not isinstance(obj, (str, bytes, torch.Tensor)):
            for sub, val in vars(obj).items():
                if isinstance(val, torch.nn.Module):
                    modules.append((obj, sub, val, f"{name}.{sub}"))
    if not modules:
        raise RuntimeError("适配器里没有可编译的 nn.Module，无法启用 TensorRT")

    log(f"进度 25%：开始编译 {len(modules)} 个模块（首次可能较慢）")
    for i, (owner, attr, obj, name) in enumerate(modules):
        log(f"进度 {30 + int(50 * (i + 1) / len(modules))}%：编译模块 {name}")
        setattr(owner, attr, torch.compile(obj, backend="tensorrt", dynamic=False))

    # torch.compile 是惰性的：必须真跑一次才会触发 TensorRT 引擎构建，
    # 否则「编译阶段」只是空过。这里用 128x128 假帧跑一遍适配器入口。
    if hasattr(adapter, "inference_ts"):
        log("进度 80%：用 128x128 假帧触发 TensorRT 引擎构建")
        dummy = torch.zeros(1, 3, 128, 128, device=DEVICE)
        adapter.inference_ts(dummy, dummy.clone(), [0.5])
        log("进度 95%：TensorRT 引擎构建完成")
    else:
        log("进度 95%：适配器未提供 inference_ts，引擎将在首次推理时构建")

    log("进度 100%：TensorRT 编译完成")
    return adapter


def main():
    a = parse_args()
    apply_threads(a.threads)

    # 流水线第一步：只编译 TensorRT（不读帧），缺少组件/编译失败直接非零退出
    if a.compile_only:
        log(f"TensorRT 编译验证：模型 {a.model} / 设备 {DEVICE}")
        model = load_model(a.model, a.scale)
        if a.fp16 and DEVICE.type == "cuda":
            model = wrap_fp16(model)
        compile_tensorrt(model)
        log("TensorRT 编译验证通过")
        return

    if not a.input or not a.output:
        raise RuntimeError("缺少 --input / --output（仅 --compile-only 可省略）")

    files = list_frames(a.input)
    n = len(files)
    if n < 2:
        raise RuntimeError(f"输入帧太少：{n}")
    os.makedirs(a.output, exist_ok=True)

    total = a.frames if a.frames > 0 else n * a.mult
    if total <= 0:
        raise RuntimeError("目标总帧数不合法")
    log(f"模型 {a.model} / 输入 {n} 帧 → 输出 {total} 帧 / 设备 {DEVICE} / 光流缩放 {a.scale}"
        + (f" / 线程 {a.threads}" if a.threads > 0 else "")
        + (f" / {'FP16 降低画质' if a.fp16 else 'FP32'}" if DEVICE.type == "cuda" else ""))

    model = load_model(a.model, a.scale)
    if a.fp16 and DEVICE.type == "cuda":
        model = wrap_fp16(model)
    if a.tensorrt:
        model = compile_tensorrt(model)
    pad = getattr(model, "pad_size", 64)
    use_drba = (a.model in DRBA_KEYS) and (not a.no_drba)

    # 每帧的有效推理尺寸（保证能被 pad 整除）
    first = imread(files[0])
    src_h, src_w = first.shape[:2]
    if (src_h * a.scale) % pad != 0 or (src_w * a.scale) % pad != 0:
        ph = int((src_h * a.scale // pad + 1) * pad / a.scale)
        pw = int((src_w * a.scale // pad + 1) * pad / a.scale)
    else:
        ph, pw = src_h, src_w

    cache = {}

    def frame(i):
        """取第 i 帧的推理张量（滑动缓存，避免整片载入内存）"""
        i = min(max(i, 0), n - 1)
        if i not in cache:
            img = first if i == 0 else imread(files[i])
            t = torch.from_numpy(img[:, :, ::-1].copy()).permute(2, 0, 1)[None].float() / 255.0
            t = torch.nn.functional.interpolate(t, size=(ph, pw), mode="bilinear", align_corners=False)
            cache[i] = t.to(DEVICE)
            for k in [k for k in cache if k < i - 1]:
                del cache[k]
        return cache[i]

    def to_out(t):
        if t.dim() == 3:
            t = t[None]
        x = t[0].float().clamp(0, 1).permute(1, 2, 0).cpu().numpy()
        # 个别模型（GIMM-VFI）在边界像素上会吐 NaN/Inf，直接转 uint8 会得到垃圾值，先清洗
        x = np.nan_to_num(x, nan=0.0, posinf=1.0, neginf=0.0)
        x = (x[:, :, ::-1] * 255.0).round().astype(np.uint8)
        if x.shape[:2] != (src_h, src_w):
            x = cv2.resize(x, (src_w, src_h), interpolation=cv2.INTER_AREA)
        return x

    # 规划：输出第 j 帧对应源位置 p = j*(n-1)/(total-1)，落在第 i 对之间，比例 t
    plan = []
    for j in range(total):
        p = j * (n - 1) / (total - 1) if total > 1 else 0.0
        i = min(int(p), n - 2)
        plan.append((i, p - i))

    scene_cache = {}

    def is_scene(i):
        """第 i 与 i+1 帧之间是否切镜"""
        if not a.scdet:
            return False
        if i not in scene_cache:
            scene_cache[i] = bool(check_scene(frame(i), frame(i + 1), a.scdet_threshold))
        return scene_cache[i]

    t0 = time.time()
    j = 0
    done = 0
    last_report = 0
    while j < total:
        i, t = plan[j]
        if t < 1e-6:
            imwrite(os.path.join(a.output, f"{done:08d}.png"), to_out(frame(i)))
            done += 1
            j += 1
            continue

        # 同一对帧上的连续插值点合并成一次模型调用
        k = j
        ts = []
        while k < total and plan[k][0] == i and plan[k][1] > 1e-6:
            ts.append(plan[k][1])
            k += 1

        if is_scene(i) or i + 1 >= n:
            outs = [frame(i) for _ in ts]
        elif use_drba:
            # DRBA 用三帧窗口（I0/I1/I2），右侧插值点写成 1+t
            out, _ = model.inference_ts_drba(frame(i - 1), frame(i), frame(i + 1),
                                             [1.0 + x for x in ts], None, True)
            outs = out
        else:
            outs = model.inference_ts(frame(i), frame(i + 1), ts)

        for x in outs:
            imwrite(os.path.join(a.output, f"{done:08d}.png"), to_out(x))
            done += 1
        j = k

        pct = int(done * 100 / total)
        if pct >= last_report + 5 or done == total:
            last_report = pct - pct % 5
            log(f"进度 {pct}%  已写 {done}/{total} 帧  用时 {time.time() - t0:.0f}s")

    log(f"全部完成：{done} 帧，用时 {time.time() - t0:.1f}s")


if __name__ == "__main__":
    main()
