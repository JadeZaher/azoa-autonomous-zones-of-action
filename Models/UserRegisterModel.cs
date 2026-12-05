namespace AZOA.WebAPI.Models;

public class UserRegisterModel
{
    public string Username { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    /// <summary>Platform invitation token; required when <c>Registration:Mode</c> is InviteOnly.</summary>
    public string? InviteToken { get; set; }
}
