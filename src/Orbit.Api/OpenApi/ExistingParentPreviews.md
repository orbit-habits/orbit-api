# Existing parent previews

## Contents

- [Parent of an item](#parent-of-an-item)
- [Combined account changes](#combined-account-changes)

## Parent of an item

A preview item with a parent has the field `parent_habit_id`. The person can change it
through `POST /api/ai/pending-operations/{id}/revise` to another owned habit, or to null
for no parent. The revision returns the updated preview and its fingerprint. Then use the
existing confirm and execute routes.

The fingerprint binds the arguments of each item and the state of its parent. A change of
an unrelated habit does not make a preview invalid. A change of the parent does.

Pending operation items keep the optional `fieldOptions` for installed apps. The server no
longer sends it, because no preview has an open choice of a parent.

## Combined account changes

A chat turn with several held writes returns one pending operation with action key
`applyAccountChanges`. Its stored operation is `apply_account_changes`. Every member
keeps its own command, ownership checks, policy and validation. The combined
operation requires the strongest confirmation required by its members and executes
inside one transaction. A failed member rolls back the request.

The preview contains every member's items. An item's ID prefixes its original ID
with the member index, for example `0/0` or `1/<habit ID>`. Submit the returned IDs
and fingerprint through the existing revise route. Include the items to retain;
omitting an item removes it from the proposal. Each revision returns the current item
IDs and fingerprint.

A client corrects a preview through the revise route. An MCP client can use
`revise_pending_changes`, which changes the existing preview ID and keeps every item and
field that the correction does not name. The model of the chat takes the old change back
with `withdraw_changes` and prepares the right one.
The combined operation reserves its member proposals, including members removed
from its visible items. Members cannot be confirmed separately. Rejecting the
combined preview cancels those reservations; executing it consumes them. Neither
operation leaves an independent proposal available for a later approval.

Habit creation accepts parent IDs, nested children through the supported habit
depth, checklists, descriptions, emoji, schedule, start and due dates, times, end
dates, reminders, slip alerts, tags and goal IDs. Initial weekday dates use the same schedule calculation
for the preview and creation command.

The model names an existing item or an existing parent by its ID. The server does not
search a parent or an item by its title. It checks the owner of each ID before it makes
the preview, and again before the execution.
