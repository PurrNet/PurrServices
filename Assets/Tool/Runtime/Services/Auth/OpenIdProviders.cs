namespace PurrNet.Services
{
    /// <summary>
    /// The names the dashboard's "Fill in for ..." buttons give well-known sign-in services, for
    /// <see cref="SignIn.OpenId"/> and <see cref="AuthService.SignInWithBrowserAsync"/>. They match only if the project kept the suggested name
    /// on its Player sign-in page; a service saved under another name is signed in to with that name.
    /// </summary>
    /// <remarks>
    /// The game gets the ID token from the platform's own SDK and passes it as is; the server checks it against
    /// the service's published keys. Services marked "no browser sign-in" give their token to the SDK only, so
    /// <see cref="AuthService.SignInWithBrowserAsync"/> refuses them.
    /// </remarks>
    public static class OpenIdProviders
    {
        /// <summary>Google. Token: Google Sign-In / Credential Manager (Android), GoogleSignIn (iOS), or browser sign-in.</summary>
        public const string Google = "google";

        /// <summary>Sign in with Apple. Token: <c>ASAuthorizationAppleIDCredential.identityToken</c>, or browser sign-in.</summary>
        public const string Apple = "apple";

        /// <summary>Microsoft personal, work and school accounts. Token: MSAL's ID token, or browser sign-in.</summary>
        public const string Microsoft = "microsoft";

        /// <summary>Microsoft personal accounts only. Token: MSAL's ID token, or browser sign-in.</summary>
        public const string MicrosoftPersonal = "microsoft-personal";

        /// <summary>Epic Account Services. Token: <c>EOS_Auth_CopyIdToken</c> after an Epic login. No browser sign-in.</summary>
        public const string Epic = "epic";

        /// <summary>Twitch. Token: Twitch's OIDC implicit or device flow, or browser sign-in.</summary>
        public const string Twitch = "twitch";

        /// <summary>Battle.net. Token: the <c>id_token</c> of Battle.net's OAuth flow (scope <c>openid</c>). No browser sign-in.</summary>
        public const string BattleNet = "battlenet";

        /// <summary>Facebook Limited Login (iOS). Token: <c>AuthenticationToken.current.tokenString</c>. No browser sign-in.</summary>
        public const string Facebook = "facebook";
    }
}
