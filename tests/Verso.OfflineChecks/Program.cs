if (args is ["--fixture", var output]) { StorageChecks.MakeBook(output); return; }
if (args.Contains("--throughput")) { await ThroughputChecks.Run(); return; }
FocusChecks.Run();
GlossarySelectionChecks.Run();
await EngineChecks.RunAsync();
await BookSchedulingChecks.RunAsync();
await AnalysisPlanChecks.Run();
await ProviderChecks.RunAsync();
StorageChecks.Run();
BilingualChecks.Run();
ParallelRepairChecks.Run();
SelectionChecks.Run();
MaterialsExportChecks.Run();
