// Messaging diagnostics, fault injection and the journal meter are process-wide, and measurements need an idle machine.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]
