// Services/TokenService.cs
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using backend_dotnet9.Models;
using Microsoft.IdentityModel.Tokens;

namespace backend_dotnet9.Services;

public class TokenService(IConfiguration configuration)
{
    private readonly string _secretKey = configuration["JwtSettings:SecretKey"] ?? "Sergio";

    public string GenerateToken(User user)
    {
        // Asegura una clave suficientemente larga para HMAC-SHA256
        var keyBytes = Encoding.UTF8.GetBytes(_secretKey.PadRight(32, '_'));
        var securityKey = new SymmetricSecurityKey(keyBytes);
        var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id ?? string.Empty),
            new("id", user.Id ?? string.Empty),
            new("role", user.Role ?? "user"),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        if (!string.IsNullOrWhiteSpace(user.Email))
        {
            claims.Add(new Claim(JwtRegisteredClaimNames.Email, user.Email));
        }

        var token = new JwtSecurityToken(
            claims: claims,
            expires: DateTime.UtcNow.AddDays(7),
            signingCredentials: credentials
        );

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}