if (args.Contains("--test-keychain") && OperatingSystem.IsMacOS())
{
    var secrets = new Verso.Core.Providers.LocalSecrets(Directory.CreateTempSubdirectory().FullName);
    var value = Guid.NewGuid().ToString();
    secrets.Write("smoke", value);
    if (secrets.Read("smoke") != value) throw new InvalidOperationException("Credential round trip");
    secrets.Remove("smoke");
    Console.WriteLine("Keychain round trip passed");
    return;
}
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
