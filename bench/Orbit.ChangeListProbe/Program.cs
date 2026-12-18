using Orbit.ChangeListProbe;

if (args.Contains("--eighty", StringComparer.Ordinal))
    return EightyItemCases.Run();
var dryRun = args.Contains("--dry-run", StringComparer.Ordinal);
return await ProbeRunner.RunAsync(dryRun);
