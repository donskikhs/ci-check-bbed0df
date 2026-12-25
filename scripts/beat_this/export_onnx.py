import os, sys, torch, numpy as np
os.environ["TORCH_HOME"] = os.path.abspath("torch")
from beat_this.inference import load_model
m = load_model("small0", device="cpu").eval()
import beat_this.model.beat_tracker as bt
from einops import rearrange
def sum_head_forward(self, x):
    bd = self.beat_downbeat_lin(x)
    beat, downbeat = rearrange(bd, "b t c -> c b t", c=2)
    return {"beat": beat + downbeat, "downbeat": downbeat}
bt.SumHead.forward = sum_head_forward
from rotary_embedding_torch import RotaryEmbedding
for mod in m.modules():
    if isinstance(mod, RotaryEmbedding):
        mod.cache_if_possible = False
        for name in ["cached_freqs", "cached_scales"]:
            if name in mod._buffers:
                t = mod._buffers.pop(name); object.__setattr__(mod, name, t)
print("params", sum(p.numel() for p in m.parameters()))
class Wrap(torch.nn.Module):
    def __init__(s, m): super().__init__(); s.m = m
    def forward(s, x):
        o = s.m(x); return o["beat"], o["downbeat"]
w = Wrap(m).eval()
x = torch.randn(1, 1500, 128)
with torch.no_grad():
    b, d = w(x)
    torch.onnx.export(w, (x,), "BeatThisSmall.onnx", input_names=["spect"], output_names=["beat", "downbeat"],
                      opset_version=17, dynamo=False)
import onnxruntime as ort
s = ort.InferenceSession("BeatThisSmall.onnx", providers=["CPUExecutionProvider"])
for trial in range(3):
    x = torch.randn(1, 1500, 128) * (1 + trial)
    with torch.no_grad(): b, d = w(x)
    rb, rd = s.run(None, {"spect": x.numpy()})
    print("max diff beat", float(np.abs(rb - b.numpy()).max()), "downbeat", float(np.abs(rd - d.numpy()).max()))
print("size MB", os.path.getsize("BeatThisSmall.onnx") / 1e6)
