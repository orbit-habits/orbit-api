using FluentValidation;
using Orbit.Application.Common;
using Orbit.Application.Marketing.Commands;

namespace Orbit.Application.Marketing.Validators;

public class SendMarketingBroadcastCommandValidator : AbstractValidator<SendMarketingBroadcastCommand>
{
    private const int MaxSubjectLength = 200;
    private const int MaxBodyLength = 100_000;

    public SendMarketingBroadcastCommandValidator()
    {
        RuleFor(command => command.SubjectEn).NotEmpty().MaximumLength(MaxSubjectLength);
        RuleFor(command => command.SubjectPt).NotEmpty().MaximumLength(MaxSubjectLength);
        RuleFor(command => command.BodyHtmlEn).NotEmpty().MaximumLength(MaxBodyLength)
            .Must(MarketingBody.HasRequiredUnsubscribePlaceholder).WithCopy(ValidationErrorCodes.MarketingUnsubscribePlaceholder);
        RuleFor(command => command.BodyHtmlPt).NotEmpty().MaximumLength(MaxBodyLength)
            .Must(MarketingBody.HasRequiredUnsubscribePlaceholder).WithCopy(ValidationErrorCodes.MarketingUnsubscribePlaceholder);

        When(command => !string.IsNullOrWhiteSpace(command.TestEmail), () =>
            RuleFor(command => command.TestEmail).EmailAddress());
    }
}
