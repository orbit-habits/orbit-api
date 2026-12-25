# AI turn plans

The chat no longer makes a plan. This file describes the plans of stored conversations and the fields that stay for installed apps.

Chat responses, conversation display turns and stream events keep the optional `plan`. Its fields are `id` (UUID), `title` and the ordered `steps`. Each step has `id`, `text`, `status`, `tool` and `phase`, with the optional `toolCallId` and `pendingOperationId`. The status is `pending`, `running`, `done`, `failed` or `skipped`. The phase is `execution` or `approval`. The stream types `plan` and `plan_step` stay in the contract, and the server does not send them.

## Changes of a stored plan

A stored plan can have an approval step that waits for a preview. The approval endpoints update it:

- Confirmation, rejection and execution add the updated `plan` to their response. The client replaces the plan with the same ID.
- An approval sets the step to `running`. A successful execution sets it to `done`. A denial or a failure sets it to `failed`. A rejection or an expiry sets it to `skipped`. An approval alone never means `done`.
- Confirmation and rejection change the stored plan in the transaction of the preview (`PendingAgentOperationStore.SaveChangesWithConversationOutcomes`).
- The update after an execution is separate. When it fails, the server logs an error with `PendingOperationId` and keeps the primary response.

The plan is in the encrypted `ResponseJson` of the assistant turn. A read of the conversation repairs an unfinished approval step from the state of the preview and the recorded execution outcome. A consumed confirmation without an execution outcome proves no success and no rejection. The repair covers only the loaded page, takes the write lock of the user and checks `ai_conversation_recording` again before it writes. When the flag is off, the server stores and repairs no plan. The deletion of the conversation deletes the plan.
