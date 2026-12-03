// Silo kills, and the scripted model and services which every silo shares, are process-wide.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]
