using MediatR;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Calendar.Commands;

public record DismissCalendarSuggestionsCommand(Guid UserId, IReadOnlyList<Guid> SuggestionIds)
    : IRequest<Result<DismissCalendarSuggestionsResult>>;

public record DismissCalendarSuggestionsResult(IReadOnlyList<DismissCalendarSuggestionItemResult> Results);

public record DismissCalendarSuggestionItemResult(int Index, Guid SuggestionId, string Status, string? Error = null)
{
    public const string Success = "success";
    public const string NotFound = "not_found";
}

public class DismissCalendarSuggestionsCommandHandler(
    IGenericRepository<GoogleCalendarSyncSuggestion> suggestionRepository,
    IPayGateService payGate,
    IUnitOfWork unitOfWork) : IRequestHandler<DismissCalendarSuggestionsCommand, Result<DismissCalendarSuggestionsResult>>
{
    public async Task<Result<DismissCalendarSuggestionsResult>> Handle(
        DismissCalendarSuggestionsCommand request, CancellationToken cancellationToken)
    {
        var gateCheck = await payGate.CanManageCalendar(request.UserId, cancellationToken);
        if (gateCheck.IsFailure)
            return gateCheck.PropagateError<DismissCalendarSuggestionsResult>();

        var ids = request.SuggestionIds.Distinct().ToList();
        var owned = (await suggestionRepository.FindTrackedAsync(
                s => s.UserId == request.UserId && ids.Contains(s.Id), cancellationToken))
            .ToDictionary(s => s.Id);

        var utcNow = DateTime.UtcNow;
        var results = request.SuggestionIds.Select((id, index) =>
        {
            if (!owned.TryGetValue(id, out var suggestion))
                return new DismissCalendarSuggestionItemResult(index, id,
                    DismissCalendarSuggestionItemResult.NotFound, ErrorMessages.SuggestionNotFound.Message);
            suggestion.MarkDismissed(utcNow);
            return new DismissCalendarSuggestionItemResult(index, id, DismissCalendarSuggestionItemResult.Success);
        }).ToList();

        if (owned.Count > 0)
            await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Success(new DismissCalendarSuggestionsResult(results));
    }
}
