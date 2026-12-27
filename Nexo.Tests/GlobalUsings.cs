global using System.IO;
global using System.Net.Http;

// Several integration fixtures temporarily set the application's process-wide data directory.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
