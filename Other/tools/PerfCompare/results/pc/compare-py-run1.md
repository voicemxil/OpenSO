## DirectX, run 1 (upstream A / OpenSO defaults B / OpenSO matched C)
| | A | B | C |
|---|---|---|---|
| runtime | .NET 9.0.21 | .NET 10.0.13 | .NET 10.0.13 |
| backend | dx11 | dx11 | dx11 |
| backbuffer | 1920x1080 | 1920x1080 | 1920x1080 |
| default3d | False | False | False |
| args | 1920x1080 w -dx | 1920x1080 w -dx | 1920x1080 w -dx |
| entities | 355 | 355 | 355 |
| lot_open_s | 1.33 | 1.36 | 1.39 |
| gc | 58/21/0 | 113/113/0 | 228/6/1 |
| alloc_mb | 730.5 | 1402.2 | 2826.2 |
| working_set_mb | 748 | 970 | 915 |
| managed_heap_mb | 255 | 243 | 153 |
| gpu_wait_measured | False | False | False |

### near

| build | frames | paced fps | update ms | draw ms | gpu ms | cost mean | p50 | p95 | p99 | vs first |
|---|---|---|---|---|---|---|---|---|---|---|
| A | 5380 | 358.6 | 0.04 | 0.43 | 0.00 | 0.47 | 0.44 | 0.58 | 0.71 | 1.00x |
| B | 5306 | 353.0 | 0.04 | 0.63 | 0.00 | 0.67 | 0.64 | 0.78 | 1.00 | 1.42x |
| C | 15806 | 1053.7 | 0.03 | 0.34 | 0.00 | 0.37 | 0.35 | 0.44 | 0.54 | 0.78x |

### medium

| build | frames | paced fps | update ms | draw ms | gpu ms | cost mean | p50 | p95 | p99 | vs first |
|---|---|---|---|---|---|---|---|---|---|---|
| A | 4546 | 303.1 | 0.06 | 0.51 | 0.00 | 0.57 | 0.54 | 0.76 | 0.99 | 1.00x |
| B | 5237 | 349.1 | 0.04 | 0.73 | 0.00 | 0.77 | 0.73 | 0.96 | 1.21 | 1.35x |
| C | 16016 | 1067.7 | 0.03 | 0.37 | 0.00 | 0.40 | 0.39 | 0.48 | 0.61 | 0.70x |

### far

| build | frames | paced fps | update ms | draw ms | gpu ms | cost mean | p50 | p95 | p99 | vs first |
|---|---|---|---|---|---|---|---|---|---|---|
| A | 2920 | 194.6 | 0.08 | 0.61 | 0.00 | 0.69 | 0.66 | 0.98 | 1.25 | 1.00x |
| B | 5365 | 357.6 | 0.04 | 0.78 | 0.00 | 0.82 | 0.80 | 0.96 | 1.22 | 1.18x |
| C | 15987 | 1065.8 | 0.03 | 0.41 | 0.00 | 0.44 | 0.43 | 0.51 | 0.63 | 0.63x |

## OpenGL, run 1 (upstream A / OpenSO matched C, fixed backend flag)
| | A | C |
|---|---|---|
| runtime | .NET 9.0.21 | .NET 10.0.13 |
| backend | opengl | opengl |
| backbuffer | 1920x1080 | 1920x1080 |
| default3d | False | False |
| args | 1920x1080 w -gl | 1920x1080 w -gl |
| entities | 355 | 355 |
| lot_open_s | 1.80 | 1.64 |
| gc | 72/6/0 | 132/7/1 |
| alloc_mb | 898.2 | 1640.4 |
| working_set_mb | 832 | 1021 |
| managed_heap_mb | 239 | 153 |
| gpu_wait_measured | True | True |

### near

| build | frames | paced fps | update ms | draw ms | gpu ms | cost mean | p50 | p95 | p99 | vs first |
|---|---|---|---|---|---|---|---|---|---|---|
| A | 5386 | 359.0 | 0.05 | 0.74 | 0.85 | 1.64 | 1.62 | 1.90 | 2.15 | 1.00x |
| C | 10001 | 666.7 | 0.03 | 0.59 | 0.75 | 1.37 | 1.30 | 1.79 | 2.10 | 0.83x |

### medium

| build | frames | paced fps | update ms | draw ms | gpu ms | cost mean | p50 | p95 | p99 | vs first |
|---|---|---|---|---|---|---|---|---|---|---|
| A | 5391 | 359.3 | 0.05 | 0.78 | 0.89 | 1.72 | 1.72 | 1.91 | 2.15 | 1.00x |
| C | 8805 | 587.0 | 0.04 | 0.67 | 0.77 | 1.48 | 1.42 | 1.90 | 2.28 | 0.86x |

### far

| build | frames | paced fps | update ms | draw ms | gpu ms | cost mean | p50 | p95 | p99 | vs first |
|---|---|---|---|---|---|---|---|---|---|---|
| A | 5375 | 358.3 | 0.05 | 0.90 | 1.08 | 2.03 | 1.98 | 2.47 | 2.84 | 1.00x |
| C | 8728 | 581.8 | 0.04 | 0.73 | 0.82 | 1.58 | 1.54 | 1.96 | 2.23 | 0.78x |
