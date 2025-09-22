param location string
param envName string
param containerImage string
param schedule string
param cpu float = 0.5
param memory string = '1Gi'
param jobName string = 'tsql-lintx-nightly'
@secure()
param teamsWebhook string
@secure()
param adoPat string

resource env 'Microsoft.App/managedEnvironments@2024-02-02' existing = {
  name: envName
}

resource job 'Microsoft.App/jobs@2024-02-02' = {
  name: jobName
  location: location
  properties: {
    environmentId: env.id
    configuration: {
      triggerType: 'Schedule'
      scheduleTriggerConfig: {
        cronExpression: schedule
        parallelism: 1
      }
      secrets: [
        { name: 'teamsWebhook', value: teamsWebhook }
        { name: 'adoPat', value: adoPat }
      ]
      registries: [] // if env identity already has ACR pull rights
    }
    template: {
      containers: [
        {
          name: 'tsql-lintx'
          image: containerImage
          env: [
            { name: 'TEAMS_WEBHOOK', secretRef: 'teamsWebhook' }
            { name: 'ADO_PAT', secretRef: 'adoPat' }
          ]
          resources: { cpu: cpu, memory: memory }
        }
      ]
    }
  }
}
