targetScope = 'resourceGroup'

@description('Lowercase letters and digits. Used as the prefix for globally unique names.')
@minLength(3)
@maxLength(14)
param prefix string
param location string = resourceGroup().location
param openAIAccountName string
param azureOpenAIEndpoint string = 'https://${openAIAccountName}.openai.azure.com/openai/v1/'
param openAIResourceGroup string = resourceGroup().name
param liveDeployment string
param responsesDeployment string
param entraTenantId string = tenant().tenantId
param entraClientId string

@description('NTT CPaaS 使用時は契約先の HTTPS オリジンを指定。空の場合は Twilio を使用します。')
param nttBaseUrl string = ''
param nttNumber string = ''
param nttWebsocketEndpointConfigId string = ''
param twilioWebRtcEnabled bool = false
param nttWebRtcEnabled bool = false
param operatorSpeechEndpoint string = ''
param operatorSpeechApiVersion string = '2025-10-15'
param twilioRecoveryEnabled bool = true
param nttRecoveryEnabled bool = true
param nttTransferEnabled bool = true

@minValue(1)
@maxValue(3)
@description('受電権と待機者を Cosmos DB で共有します。')
param instanceCount int = 1

var useNtt = !empty(nttBaseUrl)

var suffix = uniqueString(subscription().id, resourceGroup().id)
var webName = '${prefix}-phone-${suffix}'
var storageName = '${prefix}${suffix}'
var cosmosName = '${prefix}-${suffix}'
var vaultResourceName = 'ph${take(prefix, 8)}${suffix}'
var database = 'phone'
var containers = [
  'calls'
  'settings'
  'knowledge'
  'customers'
  'cases'
]

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: take(storageName, 24)
  location: location
  kind: 'StorageV2'
  sku: {
    name: 'Standard_LRS'
  }
  properties: {
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
  }
}

resource blobs 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storage
  name: 'default'
}

resource recordings 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobs
  name: 'recordings'
  properties: {
    publicAccess: 'None'
  }
}

resource storageRetention 'Microsoft.Storage/storageAccounts/managementPolicies@2023-05-01' = {
  parent: storage
  name: 'default'
  properties: {
    policy: {
      rules: [
        {
          enabled: true
          name: 'expire-recordings'
          type: 'Lifecycle'
          definition: {
            filters: {
              blobTypes: [
                'blockBlob'
              ]
              prefixMatch: [
                'recordings/'
              ]
            }
            actions: {
              baseBlob: {
                delete: {
                  daysAfterCreationGreaterThan: 30
                }
              }
            }
          }
        }
      ]
    }
  }
}

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-05-15' = {
  name: cosmosName
  location: location
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    disableLocalAuth: true
    locations: [
      {
        locationName: location
        failoverPriority: 0
      }
    ]
    capabilities: [
      {
        name: 'EnableServerless'
      }
    ]
  }
}

resource db 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-05-15' = {
  parent: cosmos
  name: database
  properties: {
    resource: {
      id: database
    }
  }
}

resource docs 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-05-15' = [for container in containers: {
  parent: db
  name: container
  properties: {
    resource: {
      id: container
      defaultTtl: -1
      indexingPolicy: {
        automatic: true
        indexingMode: 'consistent'
        compositeIndexes: container == 'calls' ? [
          [
            {
              path: '/data/started'
              order: 'descending'
            }
            {
              path: '/id'
              order: 'descending'
            }
          ]
        ] : []
        includedPaths: [
          { path: '/*' }
        ]
        excludedPaths: container == 'calls' ? [
          { path: '/data/finalUsage/*' }
          { path: '/data/durableBatches/*' }
        ] : []
      }
      partitionKey: {
        paths: [
          '/kind'
        ]
        kind: 'Hash'
      }
    }
  }
}]

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: vaultResourceName
  location: location
  properties: {
    tenantId: entraTenantId
    enableRbacAuthorization: true
    enablePurgeProtection: true
    sku: {
      family: 'A'
      name: 'standard'
    }
  }
}

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: '${webName}-plan'
  location: location
  kind: 'linux'
  sku: {
    name: 'B1'
    capacity: instanceCount
  }
  properties: {
    reserved: true
  }
}

resource web 'Microsoft.Web/sites@2024-04-01' = {
  name: webName
  location: location
  kind: 'app,linux'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: plan.id
    clientAffinityEnabled: instanceCount == 1
    httpsOnly: true
    siteConfig: {
      alwaysOn: true
      minTlsVersion: '1.2'
      ftpsState: 'Disabled'
      webSocketsEnabled: true
      linuxFxVersion: 'DOTNETCORE|10.0'
      http20Enabled: true
    }
  }
}

resource settings 'Microsoft.Web/sites/config@2024-04-01' = {
  parent: web
  name: 'appsettings'
  properties: {
    ASPNETCORE_ENVIRONMENT: 'Production'
    Phone__PublicOrigin: 'https://${web.properties.defaultHostName}'
    Phone__LaunchVite: 'false'
    Phone__AzureOpenAIEndpoint: azureOpenAIEndpoint
    Phone__LiveModel: liveDeployment
    Phone__ResponsesModel: responsesDeployment
    Phone__CosmosEndpoint: cosmos.properties.documentEndpoint
    Phone__CosmosDatabase: database
    Phone__BlobEndpoint: storage.properties.primaryEndpoints.blob
    Phone__BlobContainer: recordings.name
    Phone__EntraTenantId: entraTenantId
    Phone__EntraClientId: entraClientId
    Phone__EntraClientSecret: '@Microsoft.KeyVault(SecretUri=${vault.properties.vaultUri}secrets/entra-client-secret/)'
    Phone__TwilioAccountSid: useNtt ? '' : '@Microsoft.KeyVault(SecretUri=${vault.properties.vaultUri}secrets/twilio-account-sid/)'
    Phone__TwilioAuthToken: useNtt ? '' : '@Microsoft.KeyVault(SecretUri=${vault.properties.vaultUri}secrets/twilio-auth-token/)'
    Phone__TwilioRecoveryEnabled: string(!useNtt && twilioRecoveryEnabled)
    Phone__TwilioWebRtcEnabled: string(!useNtt && twilioWebRtcEnabled)
    Phone__TwilioApiKeySid: !useNtt && twilioWebRtcEnabled ? '@Microsoft.KeyVault(SecretUri=${vault.properties.vaultUri}secrets/twilio-api-key-sid/)' : ''
    Phone__TwilioApiKeySecret: !useNtt && twilioWebRtcEnabled ? '@Microsoft.KeyVault(SecretUri=${vault.properties.vaultUri}secrets/twilio-api-key-secret/)' : ''
    Phone__NttCpaasWebRtcEnabled: string(useNtt && nttWebRtcEnabled)
    Phone__OperatorSpeechEndpoint: operatorSpeechEndpoint
    Phone__OperatorSpeechApiVersion: operatorSpeechApiVersion
    Phone__TwilioNumber: useNtt ? '' : '@Microsoft.KeyVault(SecretUri=${vault.properties.vaultUri}secrets/twilio-number/)'
    Phone__NttCpaasBaseUrl: nttBaseUrl
    Phone__NttCpaasNumber: nttNumber
    Phone__NttCpaasWebsocketEndpointConfigId: nttWebsocketEndpointConfigId
    Phone__NttCpaasTransferEnabled: string(nttTransferEnabled)
    Phone__NttCpaasRecoveryEnabled: string(useNtt && nttRecoveryEnabled)
    Phone__NttCpaasApiKey: useNtt ? '@Microsoft.KeyVault(SecretUri=${vault.properties.vaultUri}secrets/ntt-api-key/)' : ''
    Phone__NttCpaasWebhookSecret: useNtt ? '@Microsoft.KeyVault(SecretUri=${vault.properties.vaultUri}secrets/ntt-webhook-secret/)' : ''
  }
}

resource blobRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: recordings
  name: guid(recordings.id, web.id, 'blob-contributor')
  properties: {
    principalId: web.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
  }
}

resource vaultRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: vault
  name: guid(vault.id, web.id, 'secret-user')
  properties: {
    principalId: web.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')
  }
}

resource cosmosRole 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-05-15' = {
  parent: cosmos
  name: guid(cosmos.id, web.id, 'cosmos-contributor')
  properties: {
    principalId: web.identity.principalId
    roleDefinitionId: '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002'
    scope: cosmos.id
  }
}

module openAIRole 'openai-access.bicep' = {
  name: '${webName}-openai-access'
  scope: resourceGroup(openAIResourceGroup)
  params: {
    accountName: openAIAccountName
    principalId: web.identity.principalId
  }
}

output origin string = 'https://${web.properties.defaultHostName}'
output appName string = web.name
output vaultName string = vault.name
