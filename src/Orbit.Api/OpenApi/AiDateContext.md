# AI dates and conversation context

The existing optional `clientContext.conversationId` links pending operations to
an account and conversation. The newest preview batch comes from those existing
operations, including their current arguments, revision and approval, edit,
rejection or expiry outcome. Approval is a proposal outcome, not independent
proof that execution succeeded. The link is retained when a proposal is revised.
The batch uses the turn's UTC creation timestamp in the existing `CreatedAtUtc`
column. Queries require both the account and conversation identifiers.

Server-owned history and image continuity are defined in
[ServerConversations.md](ServerConversations.md). The
`ai_conversation_recording` privacy gate now controls synchronous encrypted
turn storage and server history. With it off, client history remains the input.
Account reset, erasure, conversation deletion and export cover the stored turns
and private images according to that contract.

One-time creation previews always expose an editable `due_date` with type `date`.
A date or clock time supplied by the call of the model is `requested`; the
server's date default is `suggested`. Internal metadata preserves that distinction
after preparation and reopening. Editing the date clears the default marker.
The model receives account-local today and timezone, and instructions to resolve
dates implied by words, holidays, weekdays or images. The server does not route
tools or substitute answers using message patterns.

A tool result has at most 24,000 characters. A longer result ends with a note that the
rest is cut, and the model asks for less. The typed result behind it stays complete and
feeds the cards. A partial read is never evidence that omitted items do not exist.
