using Xunit.Sdk;
using Xunit.v3;

// The SDK's configuration and reporting state is process-wide; ResetForTests between parallel classes would race.
// xUnit v3 4.x replaces CollectionBehavior(DisableTestParallelization = true) with this (CS0619 otherwise).
[assembly: Parallelization(Mode = ParallelMode.None)]
