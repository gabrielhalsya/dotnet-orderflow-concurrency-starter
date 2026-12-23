namespace Oms.Application.DTOs.Auth;

public record RegisterRequestDto(string Email, string Password, string FullName);

public record LoginRequestDto(string Email, string Password);

public record AuthResponseDto(string Token, Guid UserId, string Email, string FullName, string Role);
