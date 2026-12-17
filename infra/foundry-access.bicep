param accountName string
param projectName string
param principalId string

resource account 'Microsoft.CognitiveServices/accounts@2025-06-01' existing = {
  name: accountName
}

resource project 'Microsoft.CognitiveServices/accounts/projects@2025-06-01' existing = {
  parent: account
  name: projectName
}

resource user 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(projectName)) {
  scope: project
  name: guid(project.id, principalId, 'foundry-user')
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '53ca6127-db72-4b80-b1b0-d745d6d5456d')
  }
}

resource inference 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (empty(projectName)) {
  scope: account
  name: guid(account.id, principalId, 'openai-user')
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd')
  }
}
