steps:
  - script: |
      mkdir -p "$(Build.SourcesDirectory)/CodeAnalysisLogs"
      /app/TsqlLintX scan-ado \
        --org "$(System.TeamFoundationCollectionUri)" \
        --project "$(System.TeamProject)" \
        --sarif-out "$(Build.SourcesDirectory)/CodeAnalysisLogs/tsql-lint.sarif"
    env:
      SYSTEM_ACCESSTOKEN: $(System.AccessToken)   # enable in pipeline permissions
    displayName: Fetch from ADO and scan
