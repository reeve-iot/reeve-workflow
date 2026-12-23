using BenchmarkDotNet.Running;
using ReeveWorkflow.Benchmarks;

await BenchmarkSwitcher.FromTypes([typeof(ExpressionBenchmarks)]).RunAsync(args);
