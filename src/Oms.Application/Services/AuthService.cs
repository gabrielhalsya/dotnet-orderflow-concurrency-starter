using Microsoft.Extensions.Logging;
using Oms.Application.DTOs.Auth;
using Oms.Application.Interfaces;
using Oms.Domain.Entities;
using Oms.Domain.Exceptions;
using Oms.Domain.Repositories;

namespace Oms.Application.Services;

public class AuthService : IAuthService
{
    private readonly IUserRepository _userRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IJwtTokenGenerator _jwtTokenGenerator;
    private readonly ILogger<AuthService> _logger;

    public AuthService(
        IUserRepository userRepository,
        IUnitOfWork unitOfWork,
        IPasswordHasher passwordHasher,
        IJwtTokenGenerator jwtTokenGenerator,
        ILogger<AuthService> logger)
    {
        _userRepository = userRepository;
        _unitOfWork = unitOfWork;
        _passwordHasher = passwordHasher;
        _jwtTokenGenerator = jwtTokenGenerator;
        _logger = logger;
    }

    public async Task<AuthResponseDto> RegisterAsync(RegisterRequestDto request, CancellationToken cancellationToken = default)
    {
        var email = request.Email.Trim().ToLowerInvariant();
        if (await _userRepository.ExistsAsync(email, cancellationToken))
        {
            throw new ArgumentException($"A user with email '{email}' already exists.", nameof(request.Email));
        }

        var passwordHash = _passwordHasher.HashPassword(request.Password);
        var user = new User(
            Guid.NewGuid(),
            email,
            passwordHash,
            request.FullName,
            Roles.Customer);

        await _userRepository.AddAsync(user, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("User {UserId} registered successfully with role {Role}", user.Id, user.Role);

        var token = _jwtTokenGenerator.GenerateToken(user);
        return new AuthResponseDto(token, user.Id, user.Email, user.FullName, user.Role);
    }

    public async Task<AuthResponseDto> LoginAsync(LoginRequestDto request, CancellationToken cancellationToken = default)
    {
        var email = request.Email.Trim().ToLowerInvariant();
        var user = await _userRepository.GetByEmailAsync(email, cancellationToken);

        if (user == null || !_passwordHasher.VerifyPassword(request.Password, user.PasswordHash))
        {
            _logger.LogWarning("Failed login attempt for email {Email}", email);
            throw new UnauthorizedAccessException("Invalid email or password.");
        }

        var token = _jwtTokenGenerator.GenerateToken(user);
        _logger.LogInformation("User {UserId} logged in successfully", user.Id);

        return new AuthResponseDto(token, user.Id, user.Email, user.FullName, user.Role);
    }
}
