// Silo kills and the shared model are process-wide, and measurements need an idle machine.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]
