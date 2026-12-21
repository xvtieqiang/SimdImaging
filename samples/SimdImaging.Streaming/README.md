# SimdImaging.Streaming

English | [简体中文](README.zh-CN.md)

A minimal console demo of file-to-file streaming transcode with `ImageTranscode`. It shows the property that separates the streaming path from `Load → Pipe → Save`: resident memory is bounded by the row window and ring buffers, not by image height.

## Run

```bash
dotnet run -c Release --project samples/SimdImaging.Streaming
```

With no arguments the program generates a synthetic 7680×4320 PNG, then runs the transcode in a fresh child process and prints that child's report. Pass paths to transcode your own file instead:

```bash
dotnet run -c Release --project samples/SimdImaging.Streaming -- input.jpg output.png
```

## What the output means

| Line | Meaning |
|---|---|
| `mode` | `Streamed` when the plan, decoder and encoder all ran as row streams; `Materialized` when a step or codec needs the whole image |
| `engine` | The peak working bytes the engine reserved (`PeakWorkingBytes`) and the estimate made before the run (`PredictedWorkingBytes`) |
| `process` | `WorkingSet64` peak minus the baseline taken after a full GC in the child process; this is a cold-process reading, not a steady-state average |
| `managed` | Bytes allocated on the managed heap during the transcode |

The 8K copy scenario is the one recorded in [docs/measurements.md](../../docs/measurements.md): streaming 21.6 MiB versus 401.4 MiB for this library's whole-image path on the same input. That run predates metadata preservation being on by default; the current default adds one pass over the compressed file, and the synthetic 8K input reads about 24–27 MiB. Numbers depend on the machine and load; run the demo on your own file to see the shape on your data.
