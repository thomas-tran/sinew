using BenchmarkDotNet.Running;
using Sinew.Benchmarks;

BenchmarkSwitcher.FromAssembly(typeof(DispatchBenchmarks).Assembly).Run(args);
