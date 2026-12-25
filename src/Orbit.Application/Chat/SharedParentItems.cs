
namespace Orbit.Application.Chat;

/// <summary>
/// The filter form of <c>bulk_update_habits</c> with one destination for every selected habit. It becomes the per-habit
/// form, so the preview, the stored operation and the save are the ones of <c>items</c>. The shared destination follows
/// <c>issueBatchUpdate</c> of https://github.com/linear/linear/blob/master/packages/sdk/src/schema.graphql, which takes the
/// record ids and one partial record with its parent.
/// </summary>
public static class SharedParentItems
{
    public const string Parent = "parent_habit_id";
}
