// Stage 1: the Key Vault that holds every generated secret, and the storage account the VMs download
// published builds from. Deployed before main.bicep so main can read its passwords from the vault.
param location string = resourceGroup().location
@description('Object id of whoever runs up.sh; gets write access to secrets and artifacts.')
param deployerObjectId string
param deployerPrincipalType string = 'ServicePrincipal'

var suffix = uniqueString(resourceGroup().id)
var tags = { project: 'envorch-poc', isolation: 'isolated' }

resource kv 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: 'kv-envorch-${take(suffix, 10)}'
  location: location
  tags: tags
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enabledForTemplateDeployment: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    publicNetworkAccess: 'Enabled'
  }
}

resource st 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: 'stenvorch${take(suffix, 12)}'
  location: location
  tags: tags
  sku: { name: 'Standard_LRS' }
  kind: 'StorageV2'
  properties: {
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
  }
}

resource blobs 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = { parent: st, name: 'default' }
resource artifacts 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = { parent: blobs, name: 'artifacts' }

var kvSecretsOfficer = 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7'
var blobDataContributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'

resource deployerKv 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(kv.id, deployerObjectId, kvSecretsOfficer)
  scope: kv
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', kvSecretsOfficer)
    principalId: deployerObjectId
    principalType: deployerPrincipalType
  }
}

resource deployerBlob 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(st.id, deployerObjectId, blobDataContributor)
  scope: st
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', blobDataContributor)
    principalId: deployerObjectId
    principalType: deployerPrincipalType
  }
}

output keyVaultName string = kv.name
output keyVaultId string = kv.id
output storageAccountName string = st.name
