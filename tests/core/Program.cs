using SkyFawkes.CoreChecks;

var checks = new CheckRunner();

// Check groups, one call each. Add new groups here.
checks.Run(GeometryChecks.Run);
checks.Run(GpuChecks.Run);
checks.Run(PhysicsChecks.Run);
checks.Run(SkyFawkes.Checks.SettingsChecks.Run);
checks.Run(AeroObjChecks.Run);

return checks.Summarize();
