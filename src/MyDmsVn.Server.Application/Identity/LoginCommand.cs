using MyDmsVn.Contracts;

namespace MyDmsVn.Server.Application.Identity
{
    public sealed class LoginCommand : ApplicationRequest<CurrentUserDto>
    {
        public LoginCommand(string username, string password)
        {
            Username = username;
            Password = password;
        }

        private VerifiedCredential? _credential;

        public VerifiedCredential GetVerifiedCredential() =>
            _credential ?? throw new System.InvalidOperationException("Login did not verify a credential.");

        internal void SetVerifiedCredential(VerifiedCredential credential) => _credential = credential;

        public string Username { get; }
        public string Password { get; }
    }
}
