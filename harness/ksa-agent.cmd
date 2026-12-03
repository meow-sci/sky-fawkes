@echo off
rem Runs the ksa-agent CLI, building it first when its output is missing.
rem Everything also works without this script: dotnet harness\artifacts\bin\ksa-agent.dll <command> ...
rem The build's output goes to stderr, so stdout keeps carrying only the command's JSON.
setlocal
set "KSA_AGENT_CLI=%~dp0artifacts\bin\ksa-agent.dll"
if not exist "%KSA_AGENT_CLI%" (
  echo ksa-agent: building the CLI ^(first run^) 1>&2
  dotnet build "%~dp0src\KsaAgent\KsaAgent.csproj" -c Release -v q -nologo --disable-build-servers <NUL 1>&2
  if errorlevel 1 (
    echo ksa-agent: building the CLI failed 1>&2
    exit /b 1
  )
)
dotnet "%KSA_AGENT_CLI%" %*
exit /b %ERRORLEVEL%
