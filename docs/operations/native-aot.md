# NativeAOT and trimming

Every NuGet package except `ReeveWorkflow.Machine.Testing` sets `IsAotCompatible`, and the repository builds them with the trim and AOT analyzer warnings as
errors. A host published with `PublishAot` or `PublishTrimmed` gets no warning from the packages it does not call.
The warnings it does get name the members that need a process able to generate code at run time.

## What runs in a NativeAOT process

| Package | In a NativeAOT process |
| --- | --- |
| `ReeveWorkflow.Abstractions`, `ReeveWorkflow.Core`, `ReeveWorkflow.Blocks`, `ReeveWorkflow.Machine` | Yes. The engine, the compiler, the expression language, the standard blocks and the machine program. |
| `ReeveWorkflow.Machine.Testing` | No, and it has no need to: it is test support that compares run history by reflection. |
| `ReeveWorkflow.AspNetCore` | Yes. The endpoints are compiled by the Request Delegate Generator and carry their own JSON metadata. |
| `ReeveWorkflow.Npgsql`, `ReeveWorkflow.Redis`, `ReeveWorkflow.DependencyInjection` | Yes. |
| `ReeveWorkflow.EntityFrameworkCore`, `ReeveWorkflow.EntityFrameworkCore.PostgreSql` | No: they need dynamic code. See below. |
| `ReeveWorkflow.Editor`, `ReeveWorkflow.History`, `ReeveWorkflow.Debug` | Only as far as the EF Core persistence they depend on, so no. |

A NativeAOT host that keeps the engine composes it itself (`WorkflowCompilationService`, `WorkflowEngine` and the
options in [configuration.md](configuration.md#options-of-a-hand-composed-engine)) and supplies its own stores for the
host seams. [examples/aot-consumer](../../examples/aot-consumer/README.md) does that against PostgreSQL through Npgsql.

## The EF Core persistence needs dynamic code

`AddWorkflows`, the `WorkflowDbContext` constructor and the design-time factory carry `RequiresUnreferencedCode` and
`RequiresDynamicCode`. EF Core builds its model and its queries at run time. In a NativeAOT process it needs a compiled
model and precompiled queries, and both are generated for one database provider. The persistence packages are
provider-agnostic: the host picks the provider, so they cannot ship either. A host that wants the library's tables
runs them in a process that can generate code: a JIT process, or a plugin loaded into one.

`EnsureWorkflowsDatabaseAsync` (any mode but `None`), `IWorkflowSchemaMigrator.MigrateAsync` and the compilation
sweep's schema check refuse to run without dynamic code. They throw `WorkflowDatabaseNotReadyException`, which says to
apply the migrations from another process, with an EF migrations bundle or the SQL script, and to start this one with
`WorkflowDatabaseMode.None`.

## Registering a value-type port type

A port type's collection, map and nullable forms are CLR types the library builds from the registered type:
`IReadOnlyList<T>`, `IReadOnlyDictionary<string, T>` and `T?`. For a reference type that needs no generated code. For
a value type it does, so a NativeAOT host builds a value-type atom or constructor record with the generic factory:

```csharp
var registry = new WorkflowTypeRegistry(
[
    WorkflowTypeRecord.For<Celsius>("Celsius") with { JsonTypeInfo = HostJsonContext.Default.Celsius },
    WorkflowTypeConstructorRecord.For<Gauge>("Gauge") with { AllowedArguments = ["Int", "Number"] },
]);
```

`For<T>` builds the same record as `new WorkflowTypeRecord(name, typeof(T))`; a plugin registering through
`IWorkflowTypeRegistry.Register` uses it the same way. A JIT process accepts either. In a NativeAOT process a
value-type record built with the constructor is refused as `port-type-registration-invalid`, and the message names the
`For<T>` call to use instead.

## JSON

The library reads and writes its own types through source-generated contexts. Its stored documents (definitions,
checkpoints, wait configurations, run state) are written byte for byte as the reflection serializer wrote them.

- **HTTP.** The endpoints take the host's `Microsoft.AspNetCore.Http.Json.JsonOptions` (naming policy, converters,
  encoder) and add the library's own metadata behind the host's resolver. A host whose resolver knows none of the
  library's types is answered as a reflecting host is. A port value of a host type is written with the host's metadata
  for it when the host's resolver has some, and otherwise with the record's `JsonTypeInfo`, whose naming is the
  record's and not the host's. A NativeAOT host that wants its web naming on those values adds its own
  source-generated context to the options:
  `services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, HostJsonContext.Default))`.
- **Run journal and traces.** A JIT process writes a port value of a host type by reflection with the default naming,
  as it always has. A NativeAOT process has no reflection to fall back on and writes it with the record's
  `JsonTypeInfo`; a type with none is refused with a `NotSupportedException` that names it. Give every host port type
  a `JsonTypeInfo` generated with the default naming, so a stored value reads the same from both kinds of process.
- **Maps.** Where the library knows a value's port type (a typed input, a conversion, an expression whose source
  type is known), it reads any `IReadOnlyDictionary<string, T>` of the port's value type. Where it does not (the
  variables encoder, a block reading an untyped value), it knows a value as a map when it is a map
  the library built (`ClosedPortType.CreateMap`), an `IReadOnlyDictionary<string, object?>`, an
  `IDictionary<string, object?>` or a non-generic `IDictionary` whose keys are strings. `Dictionary<,>`,
  `ReadOnlyDictionary<,>`, the immutable and the frozen dictionaries all qualify. A host type that implements
  `IReadOnlyDictionary<string, T>` and nothing else is not read as a map there, in either kind of process.

## Checking a change locally

[examples/aot-consumer](../../examples/aot-consumer/README.md) is a small host published with NativeAOT. Its
`check.sh` starts a throwaway PostgreSQL container, runs the host once under the JIT and once as a native binary, and
fails on any trim or AOT warning or any failed check. It is not a CI job.
