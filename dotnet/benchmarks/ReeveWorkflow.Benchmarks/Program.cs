using BenchmarkDotNet.Running;
using ReeveWorkflow.Benchmarks;

BenchmarkSwitcher.FromTypes([typeof(ExpressionBenchmarks)]).Run(args);
