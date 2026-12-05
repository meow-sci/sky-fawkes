using KsaAgent.Checks;

// Stand-in programs the launcher checks start as child processes of this one.
switch (args.FirstOrDefault())
{
    case "--fake-game":
        return FakeGame.Run(args[1..]);
    case "--sleeper":
        return FakeGame.Sleeper(args[1..]);
    case "--launch-child":
        return FakeGame.LaunchChild(args[1..]);
}

var checks = new CheckRunner();
checks.Run("bridge core", BridgeCoreChecks.Run);
checks.Run("frame pacer", FramePacerChecks.Run);
checks.Run("configuration", ConfigChecks.Run);
checks.Run("settings.toml", SettingsChecks.Run);
checks.Run("deployment", DeploymentChecks.Run);
checks.Run("images", ImageChecks.Run);
checks.Run("contact sheet", ContactSheetChecks.Run);
checks.Run("scenarios and the bridge client", ScenarioChecks.Run);
checks.Run("process launch", LauncherChecks.Run);
checks.Run("cli and mcp", McpChecks.Run);
checks.Run("video", VideoChecks.Run);
return checks.Summarize();
