# Comparison of T4 candidate search methods

The bench runs the semantic stage on a ready index with vectors and compares exact search on the CPU, exact search on the GPU through ILGPU and approximate HNSW search. The first search in the list is the reference: lost candidates and lost confirmed pairs are counted, cross-project ones separately.

```powershell
dotnet run --project tests/CandidateSearch -c Release -- D:/work/App/.duplens/index.db --searches blocked,gpu,hnsw --hnsw 32:64,128:256
```

- `--hnsw k:ef` is the number of neighbors per query and the width of the graph traversal; several variants can be listed, separated by commas.
- `--methods 100000` measures only the search time on an enlarged set: the vectors are repeated with noise.
- `--profile` selects the similarity threshold.

ILGPU and HNSW are referenced only here, DupLens does not depend on them. RTX 50 graphics cards need ILGPU 1.5.3. OpenCL is used if ILGPU finds a suitable device.

The results are in [docs/quality.md](../../docs/quality.md#gpu-and-approximate-search).
