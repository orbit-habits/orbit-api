# AI answer composition

This file is the producer contract of a chat answer. It states the wire shape and the rules that a client can depend on. The instruction of the model is in `LoopInstructions.cs`. The loop is described in [the tools README](../../Orbit.Application/Chat/Tools/README.md). The date contract is in [AiDateContext.md](AiDateContext.md).

## Contents

- Capability negotiation
- How an answer is made
- Blocks of an answer
- Writes and previews
- Habit lists and metrics
- Bulk previews
- Fields that stay for installed apps
- Offers
- Stream events
- Storage
- Provider requests and truncation

## Capability negotiation

A client sends these optional fields in `clientContext`. Omission or `false` keeps the readable text path.

| Field | Use |
| --- | --- |
| `supportsParts` | The client renders `parts` of `ChatResponse`. |
| `partKinds` | The block kinds that the client renders. An empty list still gets server composition with readable text. |
| `supportsSkippedHabitRows` | The client renders `isSkippedOnDate` against the date of the list. |
| `supportsStartingStepContext` | The client copies `previousStep` to `previousStartingStep`. |
| `supportsFollowUpContext` | The client reads `followUpContext`. |
| `supportsProactiveOffers` | The client renders one next action. See "Proactive offers". |
| `supportsPendingOperationChanges` | The client renders field changes in a preview. |
| `supportsMessageAllowance` | The client reads `messageAllowanceConsumed`. |
| `conversationId` | The identity of the stored conversation. |

| `supportsToolSteps` | The client reads `step` events. |

A kind that is not in `partKinds` gets readable text. A replay of a stored answer negotiates again against the current capabilities and flags. The tools of the model are the same for each client.

An app from before `parts` reads each card in a field of its own, for example `habitList`, `goalList` or `streak`. The first card of a kind fills that field. A second card of the same kind comes as text.

A kill flag that is on disables its capability:

| Flag | Capability |
| --- | --- |
| `ai_parts_disabled` | all parts |
| `ai_ask_blocks_disabled` | `choice`, `pickList`, `question` |
| `ai_follow_ups_disabled` | `followUps`, `followUpContext` |
| `ai_period_blocks_disabled` | period blocks, metrics, rankings |
| `ai_goal_projections_disabled` | goal projection fields |
| `ai_status_blocks_disabled` | `daySummary`, `streak`, `calendar`, `gamification`, `habitMonth` |
| `ai_record_lists_disabled`, `ai_account_rows_disabled` | `recordList`, `accountRows` |
| `ai_change_preview_disabled`, `ai_tool_steps_disabled` | change previews, tool steps |

A client reads each flag of this file under its `ai_` key in `GET /api/config`. Until the contract stage, the response also serves each key under its previous prefix, such as `astra_parts_disabled` for `ai_parts_disabled`, with the state of its `ai_` key, for installed apps. An administrator changes only the `ai_` key.

The database flag `ai_block_first` is off at seed. It has two effects. When it is on, a client with parts gets the empty habit list of a metrics search as a block, and the answer to a `pickList` has a preview with no text.

Moderation replies and chat errors use `clientContext.locale`, or else the profile language. A legacy client gets HTTP 400 with `CONTENT_MODERATION_REFUSED`. A client with `supportsMessageAllowance` gets a normal response with `messageAllowanceConsumed: false`.

## How an answer is made

The model writes the answer as Markdown. It can put blocks between the words. A block is a fenced code block with the language `orbit` and one JSON object. The server splits the text and builds `parts` in the same order. `aiMessage` holds the same answer with readable text in the place of each block.

- The rows of a block come from the account and never from the model. The model sends only IDs, or the name of a card that a tool result gave.
- The server drops a block that is not valid or that names no owned record. The words stay.
- The server removes an ID that the model writes in its words.
- An answer that is empty after two rounds is a failure. A failed message costs no allowance.

When `RequireApiKeyCreationStepUp` is on, `ApiKeyManagementAuthorization` raises the `get_api_keys` read to a `PendingConfirmation` operation with `StepUp` and action key `viewApiKeys`. The chat emits no `recordList`.

## Blocks of an answer

| Block of the model | Part kind | Content |
| --- | --- | --- |
| `habits` | `habitList` | Rows of the named items, with `scope: "all"` |
| `goals` | `goalList` | The named active goals with their progress |
| `chart` | `chart` | `kind` (`bar`, `line` or `donut`), `title`, optional `unit`, 2 to 60 `points` of `label` and `value` |
| `question` | `question` | See [QuestionBlocks.md](QuestionBlocks.md) |
| `card` | The kind of the read | The typed block of one read of the same message, with its `read` metadata |
| `next` | none | Fills `followUps` with at most two messages of 40 characters |

The reads that give a card are the ones with a typed block: habit and goal lists, a month, streaks and levels, the calendar, notifications, tags, templates, keys, the profile, the plan and referrals.

A client without the `chart` kind gets the points as a Markdown table.

`StreakCard` has the optional `firstEligibleDate`, the local date of the earliest creation of an active habit. It is absent when no active habit exists.

## Writes and previews

- Each change waits for the approval of the person. The model reads that the change waits, and says so in its words.
- The server joins the changes of one message into one preview with one approval. More changes than one approval can save give more previews. It never adds a change that the model did not request.
- A change that the model takes back in the same message leaves the answer. A change of an earlier message closes when the answer that takes it back is complete.
- A failed message closes the previews that it prepared, because the person did not see them.
- `pendingOperations`, `actions` and `operations` stay compatible. The client renders each pending operation once.
- A partial result rolls back every write of the approval.
- A client without parts gets readable `aiMessage` text for a pending write. The text never claims an execution.
- Daily allowance exhaustion returns HTTP 403 with `errorCode: PAY_GATE`, and the same code on SSE errors.
- `HABIT_LIMIT_REACHED` goes to the model as an error of the call. The model names the limit and the next step.
- `update_checklist` takes `item_to_add` or `checklist_items`, never both. `item_to_add` appends one unchecked item through `AppendChecklistItemCommand`.

## Habit lists and metrics

`HabitListCardItem` has the optional nullable boolean `isSkippedOnDate`. A dated query sets it to `true` for a skipped row and `false` for other rows. An undated query omits it. A skipped row keeps `status: "none"`, and skipped entries do not count as completed or remaining.

A list with skipped rows needs `supportsSkippedHabitRows: true` and the parts, kind and dated-list capabilities. Without it, the client gets localized text. In OpenAPI, `AgentClientContext.supportsSkippedHabitRows` is `{ "type": ["null", "boolean"] }` and is not required.

The completion series of habit metrics appears only when its scheduled-completion total equals the period log count.

## Bulk previews

Bulk preview `items` have the optional nullable string `habitType`. `Task` is for one-time items. `Habit` is for recurring or flexible items. `General` is for one-time tasks with no date. The server derives it from the schedule. Null means unknown. `entityId` identifies a reused item. A reused item keeps the stored title and shows only the changed fields.

A preview of `rescheduleHabits` has complete `items`, editable `due_date` fields and `previewFingerprint`. `changes` holds only real differences.

## Fields that stay for installed apps

The chat no longer produces these values. The fields, the negotiation and the stored answers stay, so an installed app and an old conversation continue to work.

- The kinds `choice`, `pickList`, `habitSuggestions`, `oneSmallStep`, `periodTotal`, `periodComparison`, `periodInsight`, `daySummary` and `habitRanking`. The person can answer an open `choice` or `pickList` until it expires.
- `followUpContext`. New answers have only `followUps`.
- `plan` and the events `plan` and `plan_step`. See [AiPlans.md](AiPlans.md).
- `fieldOptions` of a preview item. See [ExistingParentPreviews.md](ExistingParentPreviews.md).
- `clientContext.previousStartingStep`. The server validates it. The model does not read it.

A stored `oneSmallStep` part has this shape:

```json
{
  "type": "block",
  "kind": "oneSmallStep",
  "block": {
    "suggestion": { "goal": "Study", "step": "Open the book", "language": "en" },
    "actions": [
      { "id": "smaller", "label": "Smaller", "message": "Give me an even smaller starting step for \"Study\". The previous step was \"Open the book\".", "previousStep": { "goal": "Study", "step": "Open the book", "language": "en" } },
      { "id": "saveTask", "label": "Save as task", "message": "Save \"Open the book\" as a task." },
      { "id": "saveChecklistItem", "label": "Save as checklist item", "message": "Add \"Open the book\" to a habit's checklist." }
    ]
  }
}
```

The client advertises `supportsParts: true` and `oneSmallStep` in `partKinds`. Without `supportsStartingStepContext: true`, each action has only `id`, `label` and `message`. An unsupported client gets text with only the step.

An action sends its `message` as a new chat request. An action is never a confirmation. Without `supportsStartingStepContext: true`, each action has only `id`, `label` and `message`.

A stored `followUpContext` entry has this shape:

```json
{
  "label": "Show my habits?",
  "question": "Show my habits?",
  "context": "query_habits",
  "target": "habits",
  "queryId": "11111111-1111-1111-1111-111111111111"
}
```


## Offers

A client turns on offers with `clientContext.supportsProactiveOffers: true`, `supportsParts: true`, `supportsPendingOperationChanges: true` and a nonempty `conversationId` UUID.

A chat answer holds no offer. The execution of an approved log or skip can hold `nextAction`: when it completes the last open sub-habit of a day, it offers the parent habit. `nextAction` has `offerKey`, `kind` and `label`, and the optional `surface`, `prompt`, `entityId` and `date`. No kind approves a write.

`PendingOperationChange` has the optional `provenance` (`requested`, `stored` or `suggested`) and `removal` (`offerKey`, `field`, optional `fields`). The revision endpoint accepts `items[].removeSuggestedFields`, and the MCP tool `revise_pending_changes` accepts `items[].remove_suggested_fields`. A removal restores the earlier configuration.

To select a chat action, the client sends its `offerKey` as `clientContext.selectedOfferKey` in the same conversation. The server loads the issued action by key, owner and conversation. It refreshes the bound query and needs the same revision. A stale or dismissed action returns `stale_offer` and starts nothing. A successful selection consumes the offer.

`POST /api/chat/offers/dismiss` accepts `{ "conversationId": "<uuid>", "offerKeys": ["<semantic-key>"] }` and returns 204. It takes one to 100 keys of at most 200 characters each. `clientContext.dismissedOfferKeys` reports the same event on the next turn. The server accepts only keys that it issued to the same account and conversation.

The table `ConversationOffers` stores one row for each account, conversation and semantic offer key. A dismissal survives the reissue of the offer. The server encrypts each definition. A conversation delete, an account reset and an account deletion remove the rows. Account export includes them.

## Stream events

| Event | Content |
| --- | --- |
| `started` | See [ai-turn-idempotency.md](../../../infra/ai-turn-idempotency.md). |
| `delta` | Words of the answer, while the model writes them. |
| `part` | One complete block at its place between the words. Only a client with `chart` in `partKinds` gets it. |
| `step` | The domain and the access (`read` or `write`) of a tool that starts. Only a client with `supportsToolSteps` gets it. |
| `reset` | The client removes the words and the blocks that it showed. The server sends the correct ones again. |
| `final` | The complete answer. It replaces everything that the stream showed. |
| `error` | The failure. |

The JSON of a block never comes as a `delta`. Final SSE and synchronous delivery use the same response.

A streamed call of the model can take `AI:StreamingCompletionTimeoutSeconds` (180 by default). A stream with no data for `AI:NetworkTimeoutSeconds` (60 by default) ends sooner. The complete message has 240 seconds.

## Storage

When `ai_conversation_recording` is on, `ChatResponse.conversationId` identifies the stored thread. The server writes the negotiated parts and compact tool results to the encrypted `ConversationTurns` table in `ResponseJson`. A request with a known conversation ID uses the stored history and ignores client history. [ServerConversations.md](ServerConversations.md) holds pagination, images, deletion, retention and export.

## Provider requests and truncation

`AI:ChatReasoningEffort` sets the reasoning effort of the chat. The default is `low`. Every other purpose stays at low.

The account text stays equal while the account does not change, so the provider bills it at the cache price. A change of the account comes as a list next to the message where it is new.

A habit tree has at most five levels with the root. A six-level call returns validation feedback and prepares no preview.

An `Incomplete` `max_output_tokens` round with no output usage and no text gets one retry with the same input. A run of 257 whitespace characters in function-call arguments cancels the stream and uses the same one retry. A second failure stays truncated. The server never parses partial arguments. A truncated answer keeps the words that came and ends with a sentence that says that it is partial. A truncated answer with no words and no change is a failure and costs no allowance.
