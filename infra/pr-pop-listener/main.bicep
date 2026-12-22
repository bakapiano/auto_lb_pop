targetScope = 'resourceGroup'

@description('Azure region for all resources.')
param location string = resourceGroup().location

@description('Globally unique Storage Account name (3-24 lowercase alphanumeric chars).')
param storageAccountName string

@description('Storage Queue name for incoming [pop] requests.')
param queueName string = 'pop-requests'

@description('Logic App workflow name.')
param workflowName string = 'la-pr-pop-listener'

@description('Managed Teams API Connection name in this resource group.')
param teamsConnectionName string = 'conn-regionalvote-teams'

@description('Set true to create a new Teams connection; false to reuse an existing authorized connection.')
param createTeamsConnection bool = false

@description('One or more Teams group chat IDs to monitor for [pop] commands.')
param chatIds array

@description('Azure DevOps organization name (lowercase, e.g. myorg).')
param adoOrg string

@description('Azure DevOps project name (e.g. My Project).')
param adoProject string

@description('Optional Entra ID Object ID of the local desktop user to grant Storage Queue Data Contributor.')
param ownerAadObjectId string = ''

@allowed(['Enabled', 'Disabled'])
@description('Initial state of the Logic App workflow.')
param workflowState string = 'Enabled'

var storageQueueSenderRoleId = 'c6a89b2d-59bc-44d0-9896-0f6e12d7b80a'
var storageQueueContributorRoleId = '974c5e8b-45b9-4653-ba55-5f855dd0fb88'
var teamsConnectionId = resourceId('Microsoft.Web/connections', teamsConnectionName)
var teamsManagedApiId = subscriptionResourceId('Microsoft.Web/locations/managedApis', location, 'teams')
var encodedProject = replace(adoProject, ' ', '%20')
var queueMessagesUri = 'https://${storageAccount.name}.queue.${environment().suffixes.storage}/${queueName}/messages'

resource storageAccount 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: storageAccountName
  location: location
  sku: {
    name: 'Standard_LRS'
  }
  kind: 'StorageV2'
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    supportsHttpsTrafficOnly: true
  }
}

resource queueService 'Microsoft.Storage/storageAccounts/queueServices@2023-05-01' = {
  parent: storageAccount
  name: 'default'
}

resource popQueue 'Microsoft.Storage/storageAccounts/queueServices/queues@2023-05-01' = {
  parent: queueService
  name: queueName
  properties: {}
}

resource newTeamsConnection 'Microsoft.Web/connections@2016-06-01' = if (createTeamsConnection) {
  name: teamsConnectionName
  location: location
  properties: {
    displayName: 'Teams (PR PoP Listener)'
    api: {
      id: teamsManagedApiId
    }
  }
}

resource workflow 'Microsoft.Logic/workflows@2019-05-01' = {
  name: workflowName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  dependsOn: [
    popQueue
    newTeamsConnection
  ]
  properties: {
    state: workflowState
    definition: {
      '$schema': 'https://schema.management.azure.com/providers/Microsoft.Logic/schemas/2016-06-01/workflowdefinition.json#'
      contentVersion: '1.0.0.0'
      parameters: {
        '$connections': {
          defaultValue: {}
          type: 'Object'
        }
        chatIds: {
          defaultValue: []
          type: 'Array'
        }
        adoOrg: {
          defaultValue: ''
          type: 'String'
        }
        adoProject: {
          defaultValue: ''
          type: 'String'
        }
        adoProjectEncoded: {
          defaultValue: ''
          type: 'String'
        }
      }
      triggers: {
        When_a_new_message_is_added_to_the_chat: {
          type: 'ApiConnectionWebhook'
          splitOn: '@triggerBody()?[\'value\']'
          inputs: {
            host: {
              connection: {
                name: '@parameters(\'$connections\')[\'teams\'][\'connectionId\']'
              }
            }
            path: '/beta/subscriptions/newmessagetrigger/threadType/groupchat'
            body: {
              chats: chatIds
              notificationUrl: '@{listCallbackUrl()}'
            }
          }
        }
      }
      actions: {
        Target_chat_id: {
          runAfter: {}
          type: 'Compose'
          inputs: '@coalesce(triggerBody()?[\'conversationId\'], first(parameters(\'chatIds\')))'
        }
        Get_message_details: {
          runAfter: {
            Target_chat_id: ['Succeeded']
          }
          type: 'ApiConnection'
          inputs: {
            host: {
              connection: {
                name: '@parameters(\'$connections\')[\'teams\'][\'connectionId\']'
              }
            }
            method: 'post'
            path: '/beta/teams/messages/@{encodeURIComponent(triggerBody()?[\'messageId\'])}/messageType/groupchat'
            body: {
              recipient: '@outputs(\'Target_chat_id\')'
            }
          }
        }
        Message_html: {
          runAfter: {
            Get_message_details: ['Succeeded']
          }
          type: 'Compose'
          inputs: '@toLower(coalesce(body(\'Get_message_details\')?[\'body\']?[\'content\'], \'\'))'
        }
        Message_text: {
          runAfter: {
            Get_message_details: ['Succeeded']
          }
          type: 'Compose'
          inputs: '@toLower(replace(replace(replace(if(empty(coalesce(body(\'Get_message_details\')?[\'body\']?[\'plainTextContent\'], \'\')), coalesce(body(\'Get_message_details\')?[\'body\']?[\'content\'], \'\'), body(\'Get_message_details\')?[\'body\']?[\'plainTextContent\']), \'【\', \'[\'), \'】\', \']\'), \'&nbsp;\', \' \'))'
        }
        Is_pop_command: {
          runAfter: {
            Message_html: ['Succeeded']
            Message_text: ['Succeeded']
          }
          type: 'If'
          expression: {
            and: [
              {
                equals: [
                  '@empty(body(\'Get_message_details\')?[\'from\']?[\'user\']?[\'id\'])'
                  false
                ]
              }
              {
                equals: [
                  '@empty(body(\'Get_message_details\')?[\'from\']?[\'application\']?[\'id\'])'
                  true
                ]
              }
              {
                contains: [
                  '@outputs(\'Message_text\')'
                  '[pop]'
                ]
              }
            ]
          }
          else: {
            actions: {}
          }
          actions: {
            Normalized_PR_text: {
              runAfter: {}
              type: 'Compose'
              inputs: '@replace(replace(replace(replace(replace(outputs(\'Message_html\'), concat(\'https://dev.azure.com/\', toLower(parameters(\'adoOrg\')), \'/\'), concat(\'https://\', toLower(parameters(\'adoOrg\')), \'.visualstudio.com/\')), concat(\'https://\', toLower(parameters(\'adoOrg\')), \'.visualstudio.com/defaultcollection/\'), concat(\'https://\', toLower(parameters(\'adoOrg\')), \'.visualstudio.com/\')), concat(toLower(parameters(\'adoProject\')), \'/_git/\'), concat(toLower(parameters(\'adoProjectEncoded\')), \'/_git/\')), \'&nbsp;\', \' \'), \'&amp;\', \'&\')'
            }
            PR_chunks: {
              runAfter: {
                Normalized_PR_text: ['Succeeded']
              }
              type: 'Query'
              inputs: {
                from: '@skip(split(outputs(\'Normalized_PR_text\'), concat(\'https://\', toLower(parameters(\'adoOrg\')), \'.visualstudio.com/\', toLower(parameters(\'adoProjectEncoded\')), \'/_git/\')), 1)'
                where: '@and(not(empty(first(split(item(), \'/\')))), startsWith(item(), concat(first(split(item(), \'/\')), \'/pullrequest/\')))'
              }
            }
            PR_keys: {
              runAfter: {
                PR_chunks: ['Succeeded']
              }
              type: 'Select'
              inputs: {
                from: '@body(\'PR_chunks\')'
                select: {
                  repo: '@first(split(item(), \'/\'))'
                  id: '@trim(first(split(first(split(first(split(first(split(first(split(first(split(first(split(first(split(first(split(first(split(first(split(first(split(split(item(), \'/pullrequest/\')[1], \'"\')), \'<\')), \'?\')), \'#\')), \' \')), \'/\')), \')\')), \']\')), \',\')), decodeUriComponent(\'%27\'))), decodeUriComponent(\'%0D\'))), decodeUriComponent(\'%0A\'))))'
                }
              }
            }
            Valid_PRs: {
              runAfter: {
                PR_keys: ['Succeeded']
              }
              type: 'Query'
              inputs: {
                from: '@union(body(\'PR_keys\'), body(\'PR_keys\'))'
                where: '@and(isInt(coalesce(item()?[\'id\'], \'\')), equals(string(int(if(isInt(coalesce(item()?[\'id\'], \'\')), item()?[\'id\'], \'0\'))), item()?[\'id\']), greater(int(if(isInt(coalesce(item()?[\'id\'], \'\')), item()?[\'id\'], \'0\')), 0))'
              }
            }
            Has_valid_PRs: {
              runAfter: {
                Valid_PRs: ['Succeeded']
              }
              type: 'If'
              expression: {
                greater: [
                  '@length(body(\'Valid_PRs\'))'
                  0
                ]
              }
              else: {
                actions: {}
              }
              actions: {
                PR_links: {
                  runAfter: {}
                  type: 'Select'
                  inputs: {
                    from: '@body(\'Valid_PRs\')'
                    select: '@concat(\'<a href="https://\', parameters(\'adoOrg\'), \'.visualstudio.com/\', parameters(\'adoProjectEncoded\'), \'/_git/\', item()?[\'repo\'], \'/pullrequest/\', item()?[\'id\'], \'">\', item()?[\'repo\'], \' #\', item()?[\'id\'], \'</a>\')'
                  }
                }
                Each_PR: {
                  runAfter: {
                    PR_links: ['Succeeded']
                  }
                  type: 'Foreach'
                  foreach: '@body(\'Valid_PRs\')'
                  runtimeConfiguration: {
                    concurrency: {
                      repetitions: 1
                    }
                  }
                  actions: {
                    Queue_payload: {
                      runAfter: {}
                      type: 'Compose'
                      inputs: {
                        requestKey: '@concat(coalesce(body(\'Get_message_details\')?[\'id\'], \'\'), \'-\', items(\'Each_PR\')?[\'repo\'], \'-\', items(\'Each_PR\')?[\'id\'])'
                        prUrl: '@concat(\'https://\', parameters(\'adoOrg\'), \'.visualstudio.com/\', parameters(\'adoProjectEncoded\'), \'/_git/\', items(\'Each_PR\')?[\'repo\'], \'/pullrequest/\', items(\'Each_PR\')?[\'id\'])'
                        repo: '@items(\'Each_PR\')?[\'repo\']'
                        prId: '@items(\'Each_PR\')?[\'id\']'
                        senderName: '@coalesce(body(\'Get_message_details\')?[\'from\']?[\'user\']?[\'displayName\'], \'\')'
                        senderId: '@coalesce(body(\'Get_message_details\')?[\'from\']?[\'user\']?[\'id\'], \'\')'
                        chatId: '@outputs(\'Target_chat_id\')'
                        messageId: '@coalesce(body(\'Get_message_details\')?[\'id\'], \'\')'
                        createdUtc: '@utcNow()'
                      }
                    }
                    Enqueue_pop_request: {
                      runAfter: {
                        Queue_payload: ['Succeeded']
                      }
                      type: 'Http'
                      inputs: {
                        method: 'POST'
                        uri: queueMessagesUri
                        headers: {
                          'x-ms-version': '2020-10-02'
                          'Content-Type': 'application/xml; charset=utf-8'
                        }
                        body: '<QueueMessage><MessageText>@{base64(string(outputs(\'Queue_payload\')))}</MessageText></QueueMessage>'
                        authentication: {
                          type: 'ManagedServiceIdentity'
                          audience: 'https://storage.azure.com/'
                        }
                      }
                    }
                  }
                }
                Post_queued: {
                  runAfter: {
                    Each_PR: ['Succeeded']
                  }
                  type: 'ApiConnection'
                  inputs: {
                    host: {
                      connection: {
                        name: '@parameters(\'$connections\')[\'teams\'][\'connectionId\']'
                      }
                    }
                    method: 'post'
                    path: '/beta/teams/conversation/message/poster/@{encodeURIComponent(\'Flow bot\')}/location/@{encodeURIComponent(\'Group chat\')}'
                    body: {
                      recipient: '@outputs(\'Target_chat_id\')'
                      messageBody: '<p>⏳ 已收到 @{coalesce(body(\'Get_message_details\')?[\'from\']?[\'user\']?[\'displayName\'], \'某人\')} 的 <code>[pop]</code>，已推送到本地 PoP 助手队列：@{join(body(\'PR_links\'), \'、\')}</p>'
                    }
                  }
                }
              }
            }
          }
        }
      }
    }
    parameters: {
      '$connections': {
        value: {
          teams: {
            connectionId: teamsConnectionId
            connectionName: teamsConnectionName
            id: teamsManagedApiId
          }
        }
      }
      chatIds: {
        value: chatIds
      }
      adoOrg: {
        value: adoOrg
      }
      adoProject: {
        value: adoProject
      }
      adoProjectEncoded: {
        value: encodedProject
      }
    }
  }
}

resource workflowQueueSenderRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storageAccount.id, workflow.id, storageQueueSenderRoleId)
  scope: storageAccount
  properties: {
    principalId: workflow.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageQueueSenderRoleId)
  }
}

resource ownerQueueContributorRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(ownerAadObjectId)) {
  name: guid(storageAccount.id, ownerAadObjectId, storageQueueContributorRoleId)
  scope: storageAccount
  properties: {
    principalId: ownerAadObjectId
    principalType: 'User'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageQueueContributorRoleId)
  }
}

output storageAccountName string = storageAccount.name
output queueUrl string = 'https://${storageAccount.name}.queue.${environment().suffixes.storage}/${queueName}'
output workflowName string = workflow.name
output workflowPrincipalId string = workflow.identity.principalId
