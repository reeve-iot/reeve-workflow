# aot-consumer

A small host published with NativeAOT. It proves that the packages it references (`ReeveWorkflow.AspNetCore`,
`ReeveWorkflow.Blocks`, `ReeveWorkflow.Machine`, and through them `Core` and `Abstractions`) publish without a trim or AOT warning and behave in a native binary as they do under the JIT.

The host runs workflows with its own `IWorkflowExecuteStarter` over the machine, keeps its workflows and runs in PostgreSQL through Npgsql (`PostgresWorkflowStore.cs`),
registers a value-type port type with `WorkflowTypeRecord.For<T>`, and serves the block, expression and workflow
endpoints. It then checks, against itself over HTTP and against the database:

- the port-type vocabulary, and that a value-type record built with the constructor is refused only in the native binary;
- the block catalogue, an expression preview, and a run whose outputs come back over HTTP and are stored in the journal;
- the refusals of a repeated JSON member and of an unknown workflow;
- runs through the machine with a failing node under every error policy, a retry, a wait until a time, a trigger wait,
  a map in a node's configuration, a container and a call of another workflow.

## Running it

It needs Docker and the .NET SDK with the NativeAOT prerequisites for your platform.

```bash
examples/aot-consumer/check.sh
```

The script starts a throwaway PostgreSQL container, runs the host once under the JIT and once as a native binary,
and stops at the first failure. `REEVE_AOT_POSTGRES_IMAGE` picks another image. It is not part of the solution and not
a CI job; [CONTRIBUTING.md](../../CONTRIBUTING.md#nativeaot) says when to run it.
