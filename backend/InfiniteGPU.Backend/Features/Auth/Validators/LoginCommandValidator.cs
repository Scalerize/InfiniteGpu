using FluentValidation;
using InfiniteGPU.Backend.Features.Auth.Commands;

namespace InfiniteGPU.Backend.Features.Auth.Validators;

public class LoginCommandValidator : AbstractValidator<LoginCommand>
{
    public LoginCommandValidator()
    {
        RuleFor(x => x.Email)
            .NotEmpty().WithMessage("Email is required")
            .MaximumLength(256).WithMessage("Email is too long.")
            .Must(value => value is null || !value.Any(char.IsControl)).WithMessage("Enter a valid email address.")
            .EmailAddress().WithMessage("Email must be a valid email address");

        RuleFor(x => x.Password)
            .NotEmpty().WithMessage("Password is required");
    }
}
