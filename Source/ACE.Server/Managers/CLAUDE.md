# Source/ACE.Server/Managers rules

Loaded when you Read a file under this folder.

**`PropertyManager.cs` default dictionaries are built by a generic `DictOf`.** One dictionary per value type (`DefaultBooleanProperties`, `DefaultLongProperties`, `DefaultDoubleProperties`, `DefaultStringProperties`, from `:979`), each built by `DictOf<A, V>(params (A, V)[] pairs)` (`:944`). A `Property<double>` tuple placed in the long dictionary leaves `V` with two candidate types, so the compiler reports a generic-inference error (`CS0411`), not a type mismatch: read that error as "wrong dictionary" first.

**Explicit EF transactions here need an execution strategy.** See `Source/ACE.Database/CLAUDE.md`: `BeginTransaction()` throws under the resiliency wrapper; use `CreateExecutionStrategy().Execute(...)` with an idempotent delegate.
