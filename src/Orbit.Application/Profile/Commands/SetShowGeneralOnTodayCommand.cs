using MediatR;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Profile.Commands;

public record SetShowGeneralOnTodayCommand(Guid UserId, bool Enabled, bool OnlyIfUnset = false) : IRequest<Result>, IConcurrencyRetryable;

public class SetShowGeneralOnTodayCommandHandler(
    IGenericRepository<User> userRepository,
    IUnitOfWork unitOfWork) : IRequestHandler<SetShowGeneralOnTodayCommand, Result>
{
    public async Task<Result> Handle(SetShowGeneralOnTodayCommand request, CancellationToken cancellationToken)
    {
        var user = await userRepository.FindOneTrackedAsync(
            u => u.Id == request.UserId,
            cancellationToken: cancellationToken);

        if (user is null)
            return Result.Failure(ErrorMessages.UserNotFound);

        if (request.OnlyIfUnset && user.ShowGeneralOnToday.HasValue)
            return Result.Success();

        user.SetShowGeneralOnToday(request.Enabled);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}
