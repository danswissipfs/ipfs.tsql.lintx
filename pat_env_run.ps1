$env:ADO_PAT = "<your PAT>"   # PowerShell
dotnet run --project TsqlLintX/TsqlLintX.csproj -- `
  scan-ado --org "imperialpfs" --project "IPFS" `
  --sarif-out "CodeAnalysisLogs/tsql-lint.sarif"
