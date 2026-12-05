"""Compare warmed SpireNet CPU policies on the same native game observations."""
import argparse
from math import ceil
import os
from pathlib import Path
from statistics import median
import sys
from time import perf_counter, process_time

os.environ.setdefault("OMP_WAIT_POLICY", "PASSIVE")
os.environ.setdefault("KMP_BLOCKTIME", "0")
ROOT = Path(__file__).resolve().parents[1] / "spirenet"
sys.path.insert(0, str(ROOT))
from policy import Policy, torch


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--character", default="IRONCLAD")
    parser.add_argument("--probes", type=Path)
    parser.add_argument("--reference-threads", type=int)
    parser.add_argument("--threads", type=int)
    parser.add_argument("--samples", type=int, default=60)
    parser.add_argument("--same-shape", action="store_true", help="Compare to the previous exact-shape full forward")
    args = parser.parse_args()
    args.threads = args.threads if args.threads is not None else (2 if args.character == "IRONCLAD" else 4)
    args.threads = min(os.cpu_count() or 1, args.threads)
    args.reference_threads = args.threads if args.reference_threads is None else args.reference_threads
    probes = args.probes or (ROOT / "probes" / ("" if args.character == "IRONCLAD" else args.character))
    frames = [(p.stem, p.read_bytes()) for p in sorted(probes.glob("*.frame"))]
    if not frames or min(args.samples, args.threads, args.reference_threads) < 1:
        parser.error("Provide probes and positive sample/thread counts")
    torch.set_num_interop_threads(1)
    models = []
    loads = []
    print("mode,character,threads,scene,samples,p50_ms,p95_ms,cpu_ms,load_ms,max_delta")
    for optimized, threads in [(False, args.reference_threads), (True, args.threads)]:
        torch.set_num_threads(threads)
        start = perf_counter()
        model = Policy(args.character, optimized=optimized or args.same_shape)
        if not optimized and args.same_shape:
            model.optimized = False
            del model.net._inference_table
        models.append(model)
        loads.append((perf_counter() - start) * 1000)
    thread_counts = [args.reference_threads, args.threads]
    for scene, frame in frames:
        outputs = []
        for model, threads in zip(models, thread_counts):
            torch.set_num_threads(threads)
            for _ in range(6):
                scores = model.predict(frame)
            outputs.append(scores)
        reference, candidate = outputs
        delta = max(abs(a - b) for a, b in zip(candidate, reference, strict=True))
        if candidate.index(max(candidate)) != reference.index(max(reference)) or delta > 5e-5:
            raise ValueError(f"Probability parity failure for {scene}: {delta}")
        times = [[], []]
        cpu = [0., 0.]
        # Alternate block order to limit thermal and background-load drift.
        for block, offset in enumerate(range(0, args.samples, 10)):
            for i in ((1, 0) if block % 2 else (0, 1)):
                torch.set_num_threads(thread_counts[i])
                start_cpu = process_time()
                for _ in range(min(10, args.samples - offset)):
                    start = perf_counter()
                    models[i].predict(frame)
                    times[i].append((perf_counter() - start) * 1000)
                cpu[i] += process_time() - start_cpu
        for i, mode in enumerate(("reference", "optimized")):
            p95 = sorted(times[i])[ceil(0.95 * args.samples) - 1]
            print(f"{mode},{args.character},{thread_counts[i]},{scene},{args.samples},{median(times[i]):.3f},"
                  f"{p95:.3f},{cpu[i] * 1000 / args.samples:.3f},{loads[i]:.1f},{delta if i else 0:.3g}",
                  flush=True)


if __name__ == "__main__":
    main()
