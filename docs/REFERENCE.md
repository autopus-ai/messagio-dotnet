# Messagio .NET SDK (`msgmcp`)

[설치 안내 · Installation](../README.md)

Server-side SDK for .NET 8 (`net8.0`, nullable enabled, no NuGet dependencies). It supports the generated API-key operations, CRM ingest, identity tokens and webhook verification.

Semantics match the other SDKs:

- Explicit public, P5 and CRM ingest origins. HTTPS, or HTTP only for `localhost`, `127.0.0.1`,
  `[::1]`. The workspace is bound once on the `Runtime`, never passed per call.
- Operations that declare it require a caller-supplied `Idempotency-Key`; a missing one is refused
  before anything is sent. Persist it before the call; after an ambiguous failure reconcile with
  the same key, never a new one.
- The customer email writes (`Emails.SendAsync`, `BatchAsync`, `UpdateAsync`, `CancelAsync`,
  `Domains.CreateAsync`, `Suppressions.CreateAsync`, `Templates.CreateAsync`,
  `CreateVersionAsync`, `TestAsync`) take an optional `Idempotency-Key`, as Resend does: pass
  `idempotencyKey` (1-256 visible ASCII) and it is sent verbatim; omit it and the runtime
  generates a UUID v4 for that call. Either way every attempt repeats the key, and a
  failure reports the key it carried as `MsgmcpException.IdempotencyKey`. After an ambiguous
  failure (network, timeout, 5xx) call again with that key, or supply your own key up front, so a
  repeat never sends twice. Message sends (SMS, 알림톡, RCS) still require a caller-supplied key.

  ```csharp
  try
  {
      var sent = await api.Emails.SendAsync(email); // a UUID v4 key is generated for this call
  }
  catch (MsgmcpException error)
  {
      var key = error.IdempotencyKey;               // reconcile with: api.Emails.SendAsync(email, key)
  }
  ```
- Safe retries (see Retries) and no redirects (`AllowAutoRedirect = false`; a 3xx is a protocol
  failure, code `redirect`). `delivery_unknown` is a message state, not a retry signal.
- Answers are bounded while streaming per operation (`x-msgmcp-max-response-bytes`, else 4 MiB
  for JSON and 8 MiB for files), never decompressed, strictly parsed (valid UTF-8, no duplicate
  members, bounded depth, 64 unless the operation states one, and token count) and decoded into typed models.
- Path values are percent-encoded per segment; `.` and `..` are refused. Request bodies are
  canonical JSON (no members differing only by case). Timeouts default to 10 s connect and 30 s
  overall (`MsgmcpClientOptions`); cancelling the token aborts the request (kind `Aborted`).
- A 202 `post_approval_pending` answer is a typed `PostApprovalPendingException`, never a result.
- Errors never carry the API key, URLs, request data, upstream text or an inner exception.

## Retries

Retries are on by default and apply only to calls that are safe to repeat. The contract's
`x-msgmcp-retry` on each operation decides, so the SDK never works it out from the method or the
key:

| Call | Class | On a 429, a 5xx or a network failure |
|---|---|---|
| `GET` | `safe` | retried |
| `POST` whose `Idempotency-Key` the server deduplicates | `keyed` | retried with the same key and body bytes |
| any other `POST`, `PUT`, `PATCH`, `DELETE` | `never` | one attempt, whatever the settings say |

- Two retries by default (three attempts), 0-5 allowed. The wait before retry n is uniformly random
  in `[base/2, base]` with `base = min(8 s, 500 ms x 2^(n-1))`.
- `Retry-After` in delta-seconds raises the wait. A wait above 30 s, or past the deadline, is not
  taken: the failure returns at once with its Retry-After. An HTTP-date is ignored.
- A retried call has a total deadline from its first attempt: 60 s by default, 90 s at most. Each
  attempt gets at most what remains. With zero retries the deadline does not apply, so a single
  attempt longer than 90 s needs zero retries.
- A P1 guidance of `retryable: false` stops the retries; `retryable: true` widens nothing, so a
  409 `idempotency_in_progress` returns at once for you to read the state.
- The key is made once per call, the body is encoded once, and every failure reports the key and
  how many attempts the call started.

The idempotency key deduplicates acceptance of a request. It does not make delivery exactly-once.

Set it with `new MsgmcpClientOptions { MaxRetries = n, TotalTimeout = d }`, and per call with
`api.WithMaxRetries(0)`, a copy that wins. `MaxRetries = 0` restores one attempt per call. Cancelling
the token wakes a wait at once with kind `Aborted`.

Each attempt sends a new request message with the same key and bytes.

## Quickstart

```csharp
using Msgmcp.Core;
using Msgmcp.Generated;

using var runtime = new Runtime(publicOrigin: publicOrigin, p5Origin: p5Origin, apiKey: apiKey, workspaceId: workspaceId);
var api = new MsgmcpApi(runtime);
var endpoints = await api.Webhooks.ListEndpointsAsync(cancellationToken: cancellationToken);
```

`Msgmcp.MsgmcpClient` keeps the original 17 customer methods (`SendAsync`, `PreviewAsync`,
`GetMessageAsync`, `ListMessagesAsync`, `SearchMessagesAsync`, `SummarizeMessagesAsync`,
`GetMessageMetricsAsync`, `ExportMessagesAsync`, `CreateMediaAsync`, `GetMediaAsync`,
`ListSendersAsync`, `ListSuppressionsAsync`, `GetWalletBalanceAsync`, `ListWalletEntriesAsync`,
`ExportWalletEntriesAsync`, `GetCurrentPricingAsync`, `CreateQuoteAsync`) with their friendlier
inputs and projections; each validates its input and delegates to the generated operation
(`client.Api` exposes the rest):

```csharp
using Msgmcp;

using var client = new MsgmcpClient(publicOrigin, p5Origin, apiKey);
var message = await client.SendAsync(new Composition(senderId, "+821012341234",
    Classification.Transactional, Mode.Normal, MessageType.Sms, "Hello"), persistedIdempotencyKey, cancellationToken);
// Persist message.MessageId; delivery_unknown is a state, not a retry signal.
```

| .NET method | Authority | Method/path |
|---|---|---|
| SendAsync | P5 | POST /v1/messages |
| PreviewAsync | P5 | POST /v1/messages/preview |
| GetMessageAsync | P5 | GET /v1/messages/{id} |
| ListMessagesAsync | P5 | GET /v1/messages |
| SearchMessagesAsync | P5 | GET /v1/messages/search |
| SummarizeMessagesAsync | P5 | GET /v1/messages/summary |
| GetMessageMetricsAsync | P5 | GET /v1/messages/metrics |
| ExportMessagesAsync | P5 | GET /v1/messages/export |
| CreateMediaAsync | P5 | POST /v1/media |
| GetMediaAsync | P5 | GET /v1/media/{id} |
| ListSendersAsync | public | GET /v1/senders |
| ListSuppressionsAsync | public | GET /v1/suppressions |
| GetWalletBalanceAsync | public | GET /v1/wallet/balance |
| GetCurrentPricingAsync | public | GET /v1/pricing/rates |
| ExportWalletEntriesAsync | public | GET /v1/wallet/entries/export |
| CreateQuoteAsync | public | POST /v1/pricing/quotes |
| ListWalletEntriesAsync | public | GET /v1/wallet/entries |

The contract's `messages.messageMetrics` declares no query parameters, so
`GetMessageMetricsAsync` validates its window locally and the server applies its own.

## Operations

Generated from the contract (`~` is `/v1/workspaces/{workspace_id}`, bound by the runtime).

| Call | Method/path | Origin | Scope | Idempotency-Key |
|---|---|---|---|---|
| `api.Automation.ArchiveWorkflowAsync` | POST ~/automation/workflows/{workflow_id}/archive | public | automation:write |  |
| `api.Automation.CancelRunAsync` | POST ~/automation/runs/{run_id}/cancel | public | automation:write |  |
| `api.Automation.CreateExclusionAsync` | POST ~/automation-exclusions | public | automation:write | required |
| `api.Automation.CreateExclusionLinkAsync` | POST ~/automation-exclusions/links | public | automation:write | required |
| `api.Automation.CreateRoutineEventAsync` | POST ~/automation-routines/{feature_key}/events | public | automation:trigger | required, may hold (202) |
| `api.Automation.GetCommerceConnectionAsync` | GET ~/automation/commerce/connections/{connection_id} | public | automation:read |  |
| `api.Automation.GetRunAsync` | GET ~/automation/runs/{run_id} | public | automation:read |  |
| `api.Automation.GetWorkflowAsync` | GET ~/automation/workflows/{workflow_id} | public | automation:read |  |
| `api.Automation.GetWorkflowVersionAsync` | GET ~/automation/workflows/{workflow_id}/versions/{version} | public | automation:read |  |
| `api.Automation.ListCommerceConnectionsAsync` | GET ~/automation/commerce/connections | public | automation:read |  |
| `api.Automation.ListExclusionsAsync` | GET ~/automation-exclusions | public | automation:read |  |
| `api.Automation.ListRoutinePendingPreviewAsync` | GET ~/automation-routines/{feature_key}/pending-preview | public | automation:read |  |
| `api.Automation.ListRoutinesAsync` | GET ~/automation-routines | public | automation:read |  |
| `api.Automation.ListRunsAsync` | GET ~/automation/runs | public | automation:read |  |
| `api.Automation.ListWorkflowsAsync` | GET ~/automation/workflows | public | automation:read |  |
| `api.Automation.PauseWorkflowAsync` | POST ~/automation/workflows/{workflow_id}/pause | public | automation:write |  |
| `api.Automation.ReleaseExclusionAsync` | POST ~/automation-exclusions/{exclusion_id}/release | public | automation:write | required |
| `api.Billing.CreateQuoteAsync` | POST /v1/pricing/quotes | public | billing:quote | required |
| `api.Billing.ExportWalletEntriesAsync` | GET /v1/wallet/entries/export | public | wallet:read |  |
| `api.Billing.GetCurrentPricingAsync` | GET /v1/pricing/rates | public | billing:quote |  |
| `api.Billing.GetProofDocumentAsync` | GET ~/proof-documents/{document_id} | public | wallet:read |  |
| `api.Billing.GetWalletBalanceAsync` | GET /v1/wallet/balance | public | wallet:read |  |
| `api.Billing.ListAutoRechargeAttemptsAsync` | GET ~/auto-recharge-attempts | public | wallet:read |  |
| `api.Billing.ListAutoRechargeSettingsAsync` | GET ~/auto-recharge-settings | public | wallet:read |  |
| `api.Billing.ListGrantedCreditAsync` | GET ~/granted-credit | public | wallet:read |  |
| `api.Billing.ListProofDocumentViewAsync` | GET ~/proof-documents/{document_id}/view | public | wallet:read |  |
| `api.Billing.ListProofDocumentsAsync` | GET ~/proof-documents | public | wallet:read |  |
| `api.Billing.ListPurchasedBalanceExpiryAsync` | GET ~/purchased-balance-expiry | public | wallet:read |  |
| `api.Billing.ListSettlementPeriodsAsync` | GET ~/settlement-periods | public | wallet:read |  |
| `api.Billing.ListVirtualAccountAsync` | GET ~/virtual-account | public | wallet:read |  |
| `api.Billing.ListWalletAlertSettingsAsync` | GET ~/wallet-alert-settings | public | wallet:read |  |
| `api.Billing.ListWalletEntriesAsync` | GET /v1/wallet/entries | public | wallet:read |  |
| `api.Channels.GetKakaoProfileAsync` | GET ~/kakao/profiles/{profile_id} | public | channel:read |  |
| `api.Channels.GetRcsConnectionBrandRcsStatisticsAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/rcs-statistics/{kind} | public | channel:read |  |
| `api.Channels.GetRcsConnectionBrandTemplateFallbackAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/template-fallbacks/{messagebase_id} | public | channel:read |  |
| `api.Channels.ListKakaoProfileAdChannelAsync` | GET ~/kakao-profiles/{profile_id}/ad-channel | public | channel:read |  |
| `api.Channels.ListKakaoProfileAdChannelEligibilityAsync` | GET ~/kakao-profiles/{profile_id}/ad-channel/eligibility | public | channel:read |  |
| `api.Channels.ListKakaoProfileGroupAssignmentsAsync` | GET ~/kakao/profiles/{profile_id}/group-assignments | public | channel:read |  |
| `api.Channels.ListKakaoProfilesAsync` | GET ~/kakao/profiles | public | channel:read |  |
| `api.Channels.ListRcsConnectionBrandBrandLayoutsAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/brand-layouts | public | channel:read |  |
| `api.Channels.ListRcsConnectionBrandChatbotAdminAvailabilityAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/chatbot-admin/{chatbot_id}/availability | public | channel:read |  |
| `api.Channels.ListRcsConnectionBrandTemplateFallbacksAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/template-fallbacks | public | channel:read |  |
| `api.Contacts.ApplyImportAsync` | POST ~/contact-imports/{import_id}/apply | public | contact:write | required |
| `api.Contacts.CancelImportAsync` | POST ~/contact-imports/{resource_id}/cancel | public | contact:write | required |
| `api.Contacts.CancelTransferJobAsync` | POST ~/contact-transfer-jobs/{resource_id}/cancel | public | contact:write | required |
| `api.Contacts.CleanGroupMembershipAsync` | POST ~/group-memberships:clean | public | contact:write | required |
| `api.Contacts.CleanPreviewGroupMembershipAsync` | POST ~/group-memberships:clean-preview | public | contact:write |  |
| `api.Contacts.CompareGroupAsync` | GET ~/groups:compare | public | contact:read |  |
| `api.Contacts.CopyGroupMembershipAsync` | POST ~/group-memberships:copy | public | contact:write | required |
| `api.Contacts.CreateBlockAsync` | POST ~/contact-blocks | public | suppression:write | required |
| `api.Contacts.CreateContactAsync` | POST ~/contacts | public | contact:write | required |
| `api.Contacts.CreateGroupAsync` | POST ~/groups | public | contact:write | required |
| `api.Contacts.CreateImportAsync` | POST ~/contact-imports | public | contact:write | required |
| `api.Contacts.CreateImportUploadAsync` | POST ~/contact-import-uploads | public | contact:write | required |
| `api.Contacts.CreateImportUploadContentAsync` | POST ~/contact-import-uploads/{resource_id}/content | public | contact:write | required |
| `api.Contacts.CreateRecipientFileAsync` | POST ~/recipient-files | public | contact:write |  |
| `api.Contacts.CreateRecipientFileInputAsync` | POST ~/recipient-file-inputs | public | contact:write |  |
| `api.Contacts.CreateUnsubscribe080ImportAsync` | POST ~/unsubscribe-080-imports | public | suppression:write | required |
| `api.Contacts.DeleteBlockAsync` | DELETE ~/contact-blocks/{resource_id} | public | suppression:write | required |
| `api.Contacts.DeleteContactAsync` | DELETE ~/contacts/{contact_id} | public | contact:write | required |
| `api.Contacts.DeleteGroupAsync` | DELETE ~/groups/{group_id} | public | contact:write | required |
| `api.Contacts.DeleteGroupMemberAsync` | DELETE ~/groups/{group_id}/members/{contact_id} | public | contact:write | required |
| `api.Contacts.GetBlockAsync` | GET ~/contact-blocks/{resource_id} | public | suppression:read |  |
| `api.Contacts.GetContactAsync` | GET ~/contacts/{contact_id} | public | contact:read |  |
| `api.Contacts.GetGroupAsync` | GET ~/groups/{group_id} | public | contact:read |  |
| `api.Contacts.GetImportAsync` | GET ~/contact-imports/{import_id} | public | contact:read |  |
| `api.Contacts.GetRecipientFileAsync` | GET ~/recipient-files/{file_id} | public | contact:read |  |
| `api.Contacts.GetRecipientFileRestoreAsync` | GET ~/recipient-file-restores/{restore_id} | public | contact:read |  |
| `api.Contacts.GetTransferJobAsync` | GET ~/contact-transfer-jobs/{resource_id} | public | contact:read |  |
| `api.Contacts.ImportImportUploadAsync` | POST ~/contact-import-uploads/{resource_id}/import | public | contact:write | required |
| `api.Contacts.ListBlocklistUnificationAsync` | GET ~/blocklist-unification | public | suppression:read |  |
| `api.Contacts.ListBlocksAsync` | GET ~/contact-blocks | public | suppression:read |  |
| `api.Contacts.ListContactsAsync` | GET ~/contacts | public | contact:read |  |
| `api.Contacts.ListGroupsAsync` | GET ~/groups | public | contact:read |  |
| `api.Contacts.ListImportReportAsync` | GET ~/contact-imports/{resource_id}/report | public | contact:read |  |
| `api.Contacts.ListImportRowsAsync` | GET ~/contact-imports/{import_id}/rows | public | contact:read |  |
| `api.Contacts.ListImportsAsync` | GET ~/contact-imports | public | contact:read |  |
| `api.Contacts.ListTransferJobsAsync` | GET ~/contact-transfer-jobs | public | contact:read |  |
| `api.Contacts.MoveGroupMembershipAsync` | POST ~/group-memberships:move | public | contact:write | required |
| `api.Contacts.PeekImportUploadAsync` | GET ~/contact-import-uploads/{resource_id}/peek | public | contact:read |  |
| `api.Contacts.RemoveGroupMembershipAsync` | POST ~/group-memberships:remove | public | contact:write | required |
| `api.Contacts.RestoreBlockAsync` | POST ~/contact-blocks/{resource_id}/restore | public | suppression:write | required |
| `api.Contacts.RestoreContactAsync` | POST ~/contacts/{contact_id}/restore | public | contact:write | required |
| `api.Contacts.RestoreGroupAsync` | POST ~/groups/{group_id}/restore | public | contact:write | required |
| `api.Contacts.RestoreRecipientFileInputAsync` | POST ~/recipient-file-inputs/{input_id}/restore | public | contact:write |  |
| `api.Contacts.SearchAddressBookAsync` | GET ~/address-book/search | public | contact:read |  |
| `api.Contacts.SetGroupMemberAsync` | PUT ~/groups/{group_id}/members/{contact_id} | public | contact:write | required |
| `api.Contacts.UpdateContactAsync` | PATCH ~/contacts/{contact_id} | public | contact:write | required |
| `api.Contacts.UpdateGroupAsync` | PATCH ~/groups/{group_id} | public | contact:write | required |
| `api.Crm.CountSegmentAsync` | POST ~/crm/segments:count | public | crm:read |  |
| `api.Crm.CreateAttributeAsync` | POST ~/crm/attributes | public | crm:write |  |
| `api.Crm.CreateEventNameAsync` | POST ~/crm/event-names | public | crm:write | required |
| `api.Crm.CreateFormAsync` | POST ~/crm/forms | public | crm:write | required |
| `api.Crm.CreateFormSubmissionReviewAsync` | POST ~/crm/forms/{form_id}/submissions/{submission_id}/review | public | crm:write |  |
| `api.Crm.CreateScoreRuleAsync` | POST ~/crm/score-rules | public | crm:write | required |
| `api.Crm.CreateSegmentAsync` | POST ~/crm/segments | public | crm:write | required |
| `api.Crm.CreateTagAsync` | POST ~/crm/tags | public | crm:write | required |
| `api.Crm.DeleteContactTagAsync` | DELETE ~/crm/contacts/{contact_id}/tags/{tag_id} | public | crm:write |  |
| `api.Crm.DeleteFormAsync` | DELETE ~/crm/forms/{form_id} | public | crm:write |  |
| `api.Crm.DeleteProfileAsync` | DELETE ~/crm/profiles/{profile_id} | public | crm:privacy |  |
| `api.Crm.DeleteScoreRuleAsync` | DELETE ~/crm/score-rules/{rule_id} | public | crm:write |  |
| `api.Crm.DeleteSegmentAsync` | DELETE ~/crm/segments/{segment_id} | public | crm:write |  |
| `api.Crm.DeleteTagAsync` | DELETE ~/crm/tags/{tag_id} | public | crm:write |  |
| `api.Crm.ExportProfileAsync` | GET ~/crm/profiles/{profile_id}/export | public | crm:privacy |  |
| `api.Crm.GetFormAsync` | GET ~/crm/forms/{form_id} | public | crm:read |  |
| `api.Crm.GetProfileAsync` | GET ~/crm/profiles/{profile_id} | public | crm:read |  |
| `api.Crm.GetSegmentAsync` | GET ~/crm/segments/{segment_id} | public | crm:read |  |
| `api.Crm.ListAttributesAsync` | GET ~/crm/attributes | public | crm:read |  |
| `api.Crm.ListCampaignsAsync` | GET ~/crm/campaigns | public | crm:read |  |
| `api.Crm.ListContactSendsAsync` | GET ~/crm/contacts/{contact_id}/sends | public | crm:read |  |
| `api.Crm.ListContactTagsAsync` | GET ~/crm/contacts/{contact_id}/tags | public | crm:read |  |
| `api.Crm.ListEventNamesAsync` | GET ~/crm/event-names | public | crm:read |  |
| `api.Crm.ListEventsAsync` | GET ~/crm/events | public | crm:read |  |
| `api.Crm.ListFormSubmissionsAsync` | GET ~/crm/forms/{form_id}/submissions | public | crm:read |  |
| `api.Crm.ListFormsAsync` | GET ~/crm/forms | public | crm:read |  |
| `api.Crm.ListProfileScoreAsync` | GET ~/crm/profiles/{profile_id}/score | public | crm:read |  |
| `api.Crm.ListScoreRulesAsync` | GET ~/crm/score-rules | public | crm:read |  |
| `api.Crm.ListScoreSettingsAsync` | GET ~/crm/score-settings | public | crm:read |  |
| `api.Crm.ListSegmentsAsync` | GET ~/crm/segments | public | crm:read |  |
| `api.Crm.ListSettingsAsync` | GET ~/crm/settings | public | crm:read |  |
| `api.Crm.ListTagsAsync` | GET ~/crm/tags | public | crm:read |  |
| `api.Crm.ListUsageAsync` | GET ~/crm/usage | public | crm:read |  |
| `api.Crm.SetContactTagAsync` | PUT ~/crm/contacts/{contact_id}/tags/{tag_id} | public | crm:write |  |
| `api.Crm.UpdateAttributeAsync` | PATCH ~/crm/attributes/{key} | public | crm:write |  |
| `api.Crm.UpdateEventNameAsync` | PATCH ~/crm/event-names/{name_id} | public | crm:write |  |
| `api.Crm.UpdateFormAsync` | PATCH ~/crm/forms/{form_id} | public | crm:write |  |
| `api.Crm.UpdateScoreRuleAsync` | PATCH ~/crm/score-rules/{rule_id} | public | crm:write |  |
| `api.Crm.UpdateScoreSettingsAsync` | PATCH ~/crm/score-settings | public | crm:write |  |
| `api.Crm.UpdateSegmentAsync` | PATCH ~/crm/segments/{segment_id} | public | crm:write |  |
| `api.Crm.UpdateTagAsync` | PATCH ~/crm/tags/{tag_id} | public | crm:write |  |
| `api.CrmIngest.BatchAsync` | POST /v1/batch | crm_ingest | - |  |
| `api.CrmIngest.CreateClientBatchAsync` | POST /v1/client/batch | crm_ingest | - |  |
| `api.CrmIngest.IdentifyAsync` | POST /v1/identify | crm_ingest | - |  |
| `api.CrmIngest.TrackAsync` | POST /v1/track | crm_ingest | - |  |
| `api.Messages.AggregateMessagesAsync` | GET /v1/messages/aggregate | p5 | message:read |  |
| `api.Messages.CancelKakaoAlimtalkMessageAsync` | POST ~/kakao/alimtalk/messages/{message_id}/cancel | public | message:send | may hold (202) |
| `api.Messages.CancelKakaoAlimtalkMessageGroupAsync` | POST ~/kakao/alimtalk/message-groups/{group_id}/cancel | public | message:send | may hold (202) |
| `api.Messages.CreateAudienceSnapshotAsync` | POST ~/audience-snapshots | public | message:send |  |
| `api.Messages.CreateBatchAsync` | POST ~/message-batches | public | message:send | required, may hold (202) |
| `api.Messages.CreateKakaoAlimtalkMessageAsync` | POST ~/kakao/alimtalk/messages | public | message:send | required, may hold (202) |
| `api.Messages.CreateKakaoAlimtalkMessageGroupAsync` | POST ~/kakao/alimtalk/message-groups | public | message:send | required, may hold (202) |
| `api.Messages.CreateKakaoBrandMessageAsync` | POST ~/kakao/brand-messages | public | message:send | required, may hold (202) |
| `api.Messages.CreateKakaoBrandMessageGroupAsync` | POST ~/kakao/brand-message-groups | public | message:send | required, may hold (202) |
| `api.Messages.CreateKakaoBroadcastAsync` | POST ~/kakao/broadcasts | public | message:send | may hold (202) |
| `api.Messages.CreateKakaoBroadcastEstimateAsync` | POST ~/kakao/broadcast-estimates | public | billing:quote |  |
| `api.Messages.CreateKakaoBroadcastTerminationAsync` | POST ~/kakao/broadcasts/{broadcast_id}/termination | public | message:send | may hold (202) |
| `api.Messages.CreateKakaoSendGroupCancellationAsync` | POST ~/kakao/send-groups/{group_id}/cancellation | public | message:send | may hold (202) |
| `api.Messages.CreateMediaAsync` | POST /v1/media | p5 | message:send | required |
| `api.Messages.CreateRcsMessageAsync` | POST ~/rcs/messages | public | message:send | required, may hold (202) |
| `api.Messages.CreateRcsMessageGroupAsync` | POST ~/rcs/message-groups | public | message:send | required, may hold (202) |
| `api.Messages.CreateWorkspaceMessageGroupAsync` | POST ~/message-groups | public | message:send | required, may hold (202) |
| `api.Messages.DispatchNowKakaoSendGroupAsync` | POST ~/kakao/send-groups/{group_id}/dispatch-now | public | message:send | may hold (202) |
| `api.Messages.ExportMessagesAsync` | GET /v1/messages/export | p5 | message:read |  |
| `api.Messages.GetBatchAsync` | GET ~/message-batches/{batch_id} | public | message:read |  |
| `api.Messages.GetKakaoAlimtalkMessageAsync` | GET ~/kakao/alimtalk/messages/{message_id} | public | message:read |  |
| `api.Messages.GetKakaoAlimtalkMessageGroupAsync` | GET ~/kakao/alimtalk/message-groups/{group_id} | public | message:read |  |
| `api.Messages.GetKakaoBrandMessageAsync` | GET ~/kakao/brand-messages/{message_id} | public | message:read |  |
| `api.Messages.GetKakaoBrandMessageGroupAsync` | GET ~/kakao/brand-message-groups/{group_id} | public | message:read |  |
| `api.Messages.GetKakaoBroadcastAsync` | GET ~/kakao/broadcasts/{broadcast_id} | public | message:read |  |
| `api.Messages.GetMediaAsync` | GET /v1/media/{media_id} | p5 | message:read |  |
| `api.Messages.GetMessageAsync` | GET /v1/messages/{message_id} | p5 | message:read |  |
| `api.Messages.GetMessagingExperimentAsync` | GET ~/messaging-experiments/{experiment_id} | public | message:read |  |
| `api.Messages.GetWorkspaceMessageGroupAsync` | GET ~/message-groups/{reservation_id} | public | message:read |  |
| `api.Messages.ListGroupFailedRecipientsAsync` | GET ~/message-groups/{reservation_id}/failed-recipients | public | message:read |  |
| `api.Messages.ListGroupFailureSummaryAsync` | GET ~/message-groups/{reservation_id}/failure-summary | public | message:read |  |
| `api.Messages.ListGroupMessageGroupContextAsync` | GET ~/message-groups/messages/{message_id}/group-context | public | message:read |  |
| `api.Messages.ListGroupRatesAsync` | GET ~/message-groups/rates | public | billing:quote |  |
| `api.Messages.ListKakaoAlimtalkMessageGroupsAsync` | GET ~/kakao/alimtalk/message-groups | public | message:read |  |
| `api.Messages.ListKakaoAlimtalkMessagesAsync` | GET ~/kakao/alimtalk/messages | public | message:read |  |
| `api.Messages.ListKakaoBrandMessageGroupsAsync` | GET ~/kakao/brand-message-groups | public | message:read |  |
| `api.Messages.ListKakaoBrandMessagesAsync` | GET ~/kakao/brand-messages | public | message:read |  |
| `api.Messages.ListKakaoBrandTemplateFallbackAsync` | GET ~/kakao/brand-templates/{template_id}/fallback | public | template:read |  |
| `api.Messages.ListMessagesAsync` | GET /v1/messages | p5 | message:read |  |
| `api.Messages.ListMessagingExperimentsAsync` | GET ~/messaging-experiments | public | message:read |  |
| `api.Messages.ListShortLinkMetricsAsync` | GET /v1/messages/short-link-metrics | public | message:read |  |
| `api.Messages.ListWorkspaceMessageGroupsAsync` | GET ~/message-groups | public | message:read |  |
| `api.Messages.MessageMetricsAsync` | GET /v1/messages/metrics | p5 | message:read |  |
| `api.Messages.PauseKakaoBroadcastAsync` | POST ~/kakao/broadcasts/{broadcast_id}/pause | public | message:send | may hold (202) |
| `api.Messages.PreviewAsync` | POST /v1/messages/preview | p5 | message:send |  |
| `api.Messages.ResendGroupAsync` | POST ~/message-groups/{source_group_id}/resend | public | message:send | required, may hold (202) |
| `api.Messages.ResendSourceGroupAsync` | GET ~/message-groups/{source_group_id}/resend-source | public | message:read |  |
| `api.Messages.ResumeKakaoBroadcastAsync` | POST ~/kakao/broadcasts/{broadcast_id}/resume | public | message:send | may hold (202) |
| `api.Messages.SearchMessagesAsync` | GET /v1/messages/search | p5 | message:read |  |
| `api.Messages.SendAsync` | POST /v1/messages | p5 | message:send | required, may hold (202) |
| `api.Messages.SummarizeMessagesAsync` | GET /v1/messages/summary | p5 | message:read |  |
| `api.Reservations.CancelRepeatPlanAsync` | POST ~/reservation-repeat-plans/{plan_id}/cancel | public | message:send | required, may hold (202) |
| `api.Reservations.CancelRepeatPlanRoundAsync` | POST ~/reservation-repeat-plans/{plan_id}/rounds/{ordinal}/cancel | public | message:send | required, may hold (202) |
| `api.Reservations.CancelReservationAsync` | POST ~/reservations/{reservation_id}/cancel | public | message:send | required, may hold (202) |
| `api.Reservations.CancelSplitGroupAsync` | POST ~/reservation-split-groups/{group_id}/cancel | public | message:send | required, may hold (202) |
| `api.Reservations.CancelSplitGroupBatchAsync` | POST ~/reservation-split-groups/{group_id}/batches/{ordinal}/cancel | public | message:send | required, may hold (202) |
| `api.Reservations.CreateRepeatPlanAsync` | POST ~/reservation-repeat-plans | public | message:send | required, may hold (202) |
| `api.Reservations.CreateReservationAsync` | POST ~/reservations | public | message:send | required, may hold (202) |
| `api.Reservations.CreateSplitGroupAsync` | POST ~/reservation-split-groups | public | message:send | required, may hold (202) |
| `api.Reservations.DispatchNowReservationAsync` | POST ~/reservations/{reservation_id}/dispatch-now | public | message:send | required, may hold (202) |
| `api.Reservations.GetRepeatPlanAsync` | GET ~/reservation-repeat-plans/{plan_id} | public | message:read |  |
| `api.Reservations.GetReservationAsync` | GET ~/reservations/{reservation_id} | public | message:read |  |
| `api.Reservations.GetSplitGroupAsync` | GET ~/reservation-split-groups/{group_id} | public | message:read |  |
| `api.Reservations.ListDashboardAsync` | GET ~/reservation-dashboard | public | message:read |  |
| `api.Reservations.ListRepeatPlansAsync` | GET ~/reservation-repeat-plans | public | message:read |  |
| `api.Reservations.ListReservationsAsync` | GET ~/reservations | public | message:read |  |
| `api.Reservations.ListSplitGroupsAsync` | GET ~/reservation-split-groups | public | message:read |  |
| `api.Reservations.RescheduleReservationAsync` | POST ~/reservations/{reservation_id}/reschedule | public | message:send | required, may hold (202) |
| `api.Senders.CreateSenderAsync` | POST /v1/senders | public | sender:write | may hold (202) |
| `api.Senders.GetCompanyRegistrationAsync` | GET ~/company-registrations/{company_id} | public | sender:read |  |
| `api.Senders.GetSenderAsync` | GET /v1/senders/{sender_id} | public | sender:read |  |
| `api.Senders.GetWorkspaceSenderAsync` | GET ~/senders/{sender_id} | public | sender:read |  |
| `api.Senders.ListBlockCallAssignmentAsync` | GET ~/block-call-assignment | public | suppression:read |  |
| `api.Senders.ListComposerSendersAsync` | GET /v1/composer-senders | public | sender:read |  |
| `api.Senders.ListHistoryAsync` | GET ~/senders/{sender_id}/history | public | sender:read |  |
| `api.Senders.ListNumberLimitsAsync` | GET ~/sender-number-limits | public | sender:read |  |
| `api.Senders.ListRegistrationAsync` | GET ~/senders/{sender_id}/registration | public | sender:read |  |
| `api.Senders.ListSendRestrictionAsync` | GET ~/send-restriction | public | sender:read |  |
| `api.Senders.ListSenderHistoryAsync` | GET /v1/senders/{sender_id}/history | public | sender:read |  |
| `api.Senders.ListSendersAsync` | GET /v1/senders | public | sender:read |  |
| `api.Senders.ListWorkspaceSendersAsync` | GET ~/senders | public | sender:read |  |
| `api.Suppressions.CreateSuppressionAsync` | POST /v1/suppressions | public | suppression:write |  |
| `api.Suppressions.ListSuppressionsAsync` | GET /v1/suppressions | public | suppression:read |  |
| `api.Suppressions.ReleaseSuppressionAsync` | POST /v1/suppressions/{suppression_id}/release | public | suppression:write |  |
| `api.Templates.CreateKakaoBrandAssetAsync` | POST ~/kakao/brand-assets | public | template:write |  |
| `api.Templates.CreateSavedTextAsync` | POST ~/saved-texts | p5 | template:write | required |
| `api.Templates.DeleteSavedTextAsync` | DELETE ~/saved-texts/{saved_text_id} | p5 | template:write | required |
| `api.Templates.GetKakaoProfileBrandTemplateAsync` | GET ~/kakao/profiles/{profile_id}/brand-templates/{template_id} | public | template:read |  |
| `api.Templates.GetKakaoProfileTemplateAsync` | GET ~/kakao/profiles/{profile_id}/templates/{template_id} | public | template:read |  |
| `api.Templates.GetRcsConnectionBrandTemplateAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/templates/{messagebase_id} | public | template:read |  |
| `api.Templates.GetRcsConnectionBrandTemplateCommonFormatAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/template-common-formats/{messagebase_id} | public | template:read |  |
| `api.Templates.GetRcsConnectionBrandTemplateFileAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/template-files/{file_id} | public | template:read |  |
| `api.Templates.GetRcsConnectionBrandTemplateFormAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/template-forms/{form_id} | public | template:read |  |
| `api.Templates.GetRcsConnectionBrandTemplateOperationAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/template-operations/{attempt_id} | public | template:read |  |
| `api.Templates.GetSavedTextAsync` | GET ~/saved-texts/{saved_text_id} | p5 | template:read |  |
| `api.Templates.ListKakaoBrandAssetsAsync` | GET ~/kakao/brand-assets | public | template:read |  |
| `api.Templates.ListKakaoProfileBrandTemplatesAsync` | GET ~/kakao/profiles/{profile_id}/brand-templates | public | template:read |  |
| `api.Templates.ListKakaoProfileTemplateTrashAsync` | GET ~/kakao/profiles/{profile_id}/templates/trash | public | template:read |  |
| `api.Templates.ListKakaoProfileTemplatesAsync` | GET ~/kakao/profiles/{profile_id}/templates | public | template:read |  |
| `api.Templates.ListKakaoQuickUseTemplatesAsync` | GET ~/kakao/quick-use-templates | public | template:read |  |
| `api.Templates.ListKakaoTemplateCategoriesAsync` | GET ~/kakao/template-categories | public | template:read |  |
| `api.Templates.ListRcsConnectionBrandTemplateCommonFormatsAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/template-common-formats | public | template:read |  |
| `api.Templates.ListRcsConnectionBrandTemplateFormLogoAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/template-forms/{form_id}/logo | public | template:read |  |
| `api.Templates.ListRcsConnectionBrandTemplateFormsAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/template-forms | public | template:read |  |
| `api.Templates.ListRcsConnectionBrandTemplateOperationLookupsAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/template-operation-lookups | public | template:read | required |
| `api.Templates.ListRcsConnectionBrandTemplatesAsync` | GET ~/rcs/connections/{connection_id}/brands/{brand_id}/templates | public | template:read |  |
| `api.Templates.ListSavedTextsAsync` | GET ~/saved-texts | p5 | template:read |  |
| `api.Templates.UpdateSavedTextAsync` | PATCH ~/saved-texts/{saved_text_id} | p5 | template:write | required |
| `api.Webhooks.CreateEndpointAsync` | POST ~/webhook-endpoints | public | webhook:write |  |
| `api.Webhooks.DeleteEndpointAsync` | DELETE ~/webhook-endpoints/{endpoint_id} | public | webhook:write |  |
| `api.Webhooks.ListEndpointDeliveriesAsync` | GET ~/webhook-endpoints/{endpoint_id}/deliveries | public | webhook:read |  |
| `api.Webhooks.ListEndpointsAsync` | GET ~/webhook-endpoints | public | webhook:read |  |
| `api.Webhooks.RotateSecretEndpointAsync` | POST ~/webhook-endpoints/{endpoint_id}/rotate-secret | public | webhook:write |  |
| `api.Webhooks.TestEndpointAsync` | POST ~/webhook-endpoints/{endpoint_id}/test | public | webhook:write |  |
| `api.Webhooks.UpdateEndpointAsync` | PATCH ~/webhook-endpoints/{endpoint_id} | public | webhook:write |  |

## Errors

Every failure is a `MsgmcpException` with `Kind` (`Validation`, `Http`, `Network`, `Aborted`,
`Protocol`, `BodySearchNotEnabled`), `Status`, `Code`, `RequestId` and `Reason`. Codes come
only from the declared vocabularies (the contract's `x-msgmcp-error-codes` plus the gate and route codes); anything else is
`http_error`. A refusal also reports its envelope (p1, p2, error_string) and Retry-After seconds. Typed subclasses:

- `PostApprovalPendingException` (202 `post_approval_pending`): the send is held for an
  OWNER/ADMIN approval; carries `ApprovalId`, `ExpiresAt`, `Replayed`. Nothing was sent.
- `SendAuthRequiredException` (`send_auth_required`): carries `Reason`, `SenderId`, `Bulk`.

`post_approval_rate_limited`, `send_body_noncanonical`, `send_body_unreadable`,
`send_body_too_large`, `send_sender_required`, `credential_binding_mismatch`, `content_held`,
`content_blocked` and `content_hold_failed` surface as `Code`; `foreign_access_denied` surfaces
with its `Reason`.

## Webhook signature verification

```csharp
// rawBody is the request body exactly as received, never re-serialised JSON.
bool authentic = WebhookSignature.Verify(rawBody, signatureHeader, timestampHeader, endpointSecret);
```

HMAC-SHA256 over `<Msgmcp-Timestamp>.<raw body>` keyed by the whole `whsec_` secret; any
matching `v1=` entry is accepted; the default tolerance is 300 seconds. Request-supplied input
answers `false` and never throws; only a malformed secret or a negative tolerance throws.

## CRM ingest

```csharp
using Msgmcp.Crm;

using var crm = new CrmIngestClient(publicOrigin, eventKey);   // msk_ev_<id>.<secret>
var sent = await crm.TrackAsync(new Track("order.completed") { UserId = "user-42",
    Properties = new Dictionary<string, object?> { ["total"] = 39000 } });
// Persist sent.EventId if the event may be resent; a resend counts as a duplicate.
var token = IdentityTokens.Sign("user-42", workspaceId, TimeSpan.FromDays(1), identitySecret, kid);
```

Items are validated locally in the contract's precedence order; `BatchAsync` cuts requests at
500 items / 512 KB and reports `Unsent` indexes with the `Error` when a request fails as a whole.
Retries are off by default; `new CrmIngestClient(origin, key, maxRetries: 3)` retries 429, 5xx
and network failures with the contract backoff (safe: ingest deduplicates on event id).

## Layout

- Runtime core (hand-written): `Core/` (`Runtime`, `OperationSpec`, `Wire`, `Refusal`, strict
  JSON, parameter rules), `MsgmcpException.cs`, `MsgmcpClientOptions.cs`, `WebhookSignature.cs`,
  `Crm/` (ingest + identity token).
- Generated (never edited): `Generated/*.g.cs` (`MsgmcpApi`, partial `<Family>Api` classes,
  `ErrorCodes`) and `Generated/Models/*.g.cs` (a class or enum per contract type).
- Customer facade: `MsgmcpClient.cs`, `Models.cs`, `Operations/` (input checks and answer
  projections over the generated operations).

## License

Apache License 2.0; see `LICENSE`. Copyright 2026 주식회사 메시지오 (Messagio Inc.).
