// Stage 2: an isolated network with two Windows VMs running SQL Server 2022 Developer.
//   sim-source:  the share (builds + test system folders) and the source SQL Server. No public IP.
//   sim-envhost: the environment host SQL Server, the Orchestrator and the environments. Public IP with an Azure
//                DNS name; the NSG lets in only allowedIps, on 443 (MCP) and 9000-9100 (environments).
// No peering, no gateway, no VPN: nothing connects this network to anything else.
param location string = resourceGroup().location
param keyVaultName string
param storageAccountName string
@description('Public IPs allowed in (CIDR or plain address).')
param allowedIps array
@description('Free Trial: 4 vCPUs in all, and only v7 sizes had capacity in East US 2 (Nov 2026). v7 sizes need NVMe.')
param vmSize string = 'Standard_D2s_v7'
param diskControllerType string = 'NVMe'
param adminUsername string = 'azureadmin'
@secure()
param adminPassword string
@secure()
param sqlAdminPassword string
param shutdownTime string = '1900'
param shutdownTimeZone string = 'Central Standard Time'

var suffix = uniqueString(resourceGroup().id)
var tags = { project: 'envorch-poc', isolation: 'isolated' }
var subnetPrefix = '10.40.1.0/24'
var envhostIp = '10.40.1.20'
var sourceIp = '10.40.1.10'

resource nsg 'Microsoft.Network/networkSecurityGroups@2024-01-01' = {
  name: 'nsg-envorch'
  location: location
  tags: tags
  properties: {
    securityRules: [
      {
        name: 'allow-mcp-https'
        properties: {
          priority: 100, direction: 'Inbound', access: 'Allow', protocol: 'Tcp'
          sourceAddressPrefixes: allowedIps, sourcePortRange: '*'
          destinationAddressPrefix: envhostIp, destinationPortRange: '443'
        }
      }
      {
        name: 'allow-environments'
        properties: {
          priority: 110, direction: 'Inbound', access: 'Allow', protocol: 'Tcp'
          sourceAddressPrefixes: allowedIps, sourcePortRange: '*'
          destinationAddressPrefix: envhostIp, destinationPortRange: '9000-9100'
        }
      }
      {
        name: 'deny-internet-inbound'
        properties: {
          priority: 4000, direction: 'Inbound', access: 'Deny', protocol: '*'
          sourceAddressPrefix: 'Internet', sourcePortRange: '*'
          destinationAddressPrefix: '*', destinationPortRange: '*'
        }
      }
    ]
  }
}

resource vnet 'Microsoft.Network/virtualNetworks@2024-01-01' = {
  name: 'vnet-envorch'
  location: location
  tags: tags
  properties: {
    addressSpace: { addressPrefixes: ['10.40.0.0/16'] }
    subnets: [
      // defaultOutboundAccess: sim-source has no public IP but must reach the vault, the artifact storage and
      // Windows activation. Outbound only; the NSG still decides what comes in.
      { name: 'sim', properties: { addressPrefix: subnetPrefix, networkSecurityGroup: { id: nsg.id }, defaultOutboundAccess: true } }
    ]
  }
}

resource pip 'Microsoft.Network/publicIPAddresses@2024-01-01' = {
  name: 'pip-envhost'
  location: location
  tags: tags
  sku: { name: 'Standard' }
  properties: {
    publicIPAllocationMethod: 'Static'
    dnsSettings: { domainNameLabel: 'envorch-${take(suffix, 6)}' }
  }
}

var vms = [
  { name: 'sim-source', ip: sourceIp, publicIp: false, dataDiskGb: 128, refsDiskGb: 0 }
  // sim-envhost's second disk is formatted ReFS (G:) for the attach and clone methods: block cloning needs ReFS.
  { name: 'sim-envhost', ip: envhostIp, publicIp: true, dataDiskGb: 256, refsDiskGb: 256 }
]

resource nics 'Microsoft.Network/networkInterfaces@2024-01-01' = [for v in vms: {
  name: 'nic-${v.name}'
  location: location
  tags: tags
  properties: {
    ipConfigurations: [
      {
        name: 'ipconfig1'
        properties: {
          subnet: { id: vnet.properties.subnets[0].id }
          privateIPAllocationMethod: 'Static'
          privateIPAddress: v.ip
          publicIPAddress: v.publicIp ? { id: pip.id } : null
        }
      }
    ]
  }
}]

resource vm 'Microsoft.Compute/virtualMachines@2024-07-01' = [for (v, i) in vms: {
  name: v.name
  location: location
  tags: tags
  identity: { type: 'SystemAssigned' }
  properties: {
    hardwareProfile: { vmSize: vmSize }
    osProfile: {
      computerName: v.name
      adminUsername: adminUsername
      adminPassword: adminPassword
      windowsConfiguration: { provisionVMAgent: true, enableAutomaticUpdates: true, timeZone: shutdownTimeZone }
    }
    storageProfile: {
      diskControllerType: diskControllerType
      imageReference: { publisher: 'MicrosoftSQLServer', offer: 'sql2022-ws2022', sku: 'sqldev-gen2', version: 'latest' }
      osDisk: { name: 'osdisk-${v.name}', createOption: 'FromImage', managedDisk: { storageAccountType: 'Premium_LRS' }, diskSizeGB: 128, deleteOption: 'Delete' }
      dataDisks: concat(
        [{ lun: 0, name: 'data-${v.name}', createOption: 'Empty', diskSizeGB: v.dataDiskGb, managedDisk: { storageAccountType: 'Premium_LRS' }, caching: 'None', deleteOption: 'Delete' }],
        v.refsDiskGb > 0 ? [{ lun: 1, name: 'refs-${v.name}', createOption: 'Empty', diskSizeGB: v.refsDiskGb, managedDisk: { storageAccountType: 'Premium_LRS' }, caching: 'None', deleteOption: 'Delete' }] : []
      )
    }
    networkProfile: { networkInterfaces: [{ id: nics[i].id, properties: { deleteOption: 'Delete' } }] }
    diagnosticsProfile: { bootDiagnostics: { enabled: true } }
  }
}]

// SQL Server IaaS registration: turns on SQL logins and creates the sqladmin sysadmin login, private connectivity only.
resource sqlvm 'Microsoft.SqlVirtualMachine/sqlVirtualMachines@2023-10-01' = [for (v, i) in vms: {
  name: v.name
  location: location
  tags: tags
  properties: {
    virtualMachineResourceId: vm[i].id
    sqlServerLicenseType: 'PAYG'
    serverConfigurationsManagementSettings: {
      sqlConnectivityUpdateSettings: {
        connectivityType: 'PRIVATE'
        port: 1433
        sqlAuthUpdateUserName: 'sqladmin'
        sqlAuthUpdatePassword: sqlAdminPassword
      }
    }
  }
}]

resource shutdown 'Microsoft.DevTestLab/schedules@2018-09-15' = [for (v, i) in vms: {
  name: 'shutdown-computevm-${v.name}'
  location: location
  tags: tags
  properties: {
    status: 'Enabled'
    taskType: 'ComputeVmShutdownTask'
    dailyRecurrence: { time: shutdownTime }
    timeZoneId: shutdownTimeZone
    targetResourceId: vm[i].id
    notificationSettings: { status: 'Disabled' }
  }
}]

// Each VM reads its secrets from the vault and its downloads from the artifacts container, with its own identity.
resource kv 'Microsoft.KeyVault/vaults@2023-07-01' existing = { name: keyVaultName }
resource st 'Microsoft.Storage/storageAccounts@2023-05-01' existing = { name: storageAccountName }
var kvSecretsUser = '4633458b-17de-408a-b874-0445c86b69e6'
var blobDataReader = '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1'

resource vmKv 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for (v, i) in vms: {
  name: guid(kv.id, v.name, kvSecretsUser)
  scope: kv
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', kvSecretsUser)
    principalId: vm[i].identity.principalId
    principalType: 'ServicePrincipal'
  }
}]

resource vmBlob 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for (v, i) in vms: {
  name: guid(st.id, v.name, blobDataReader)
  scope: st
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', blobDataReader)
    principalId: vm[i].identity.principalId
    principalType: 'ServicePrincipal'
  }
}]

output envhostFqdn string = pip.properties.dnsSettings.fqdn
output envhostPublicIp string = pip.properties.ipAddress
