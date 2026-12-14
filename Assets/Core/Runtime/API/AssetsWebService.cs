using System.Collections.Generic;
using System.Threading.Tasks;
using Nebula.Runtime.API.Dtos;
using Nebula.Shared.API;
using UnityEngine;
using UnityEngine.Networking;

namespace Nebula.Runtime.API
{
    public class AssetsWebservice
    {
        public bool IsAuthenticated { get; private set; }

        private readonly string _endpoint;
        private string _authToken;
        private int _authVersion;

        private const string PREFSKEY_AUTH_TOKEN = "Nebula_AuthToken";

        public AssetsWebservice(string baseUrl)
        {
            _endpoint = baseUrl.TrimEnd('/');
            OverrideAuthToken(PlayerPrefs.GetString(PREFSKEY_AUTH_TOKEN, ""));
        }

        public void OverrideAuthToken(string authToken)
        {
            _authVersion++;
            _authToken = authToken;
            IsAuthenticated = !string.IsNullOrWhiteSpace(authToken);
        }

        public async Task<WebResponse<TokenDto>> Login(LoginDto dto)
        {
            var version = ++_authVersion;
            var form = new WWWForm();
            form.AddField(nameof(dto.Email), dto.Email);
            form.AddField(nameof(dto.Password), dto.Password);

            var request = UnityWebRequest.Post($"{_endpoint}/auth/login", form);
            var response = await NebulaHttp.Send<TokenDto>(request);
            if (!response.IsSuccess) return response;
            if (version != _authVersion) return WebResponse<TokenDto>.Failed("Sign-in was superseded.");
            if (string.IsNullOrWhiteSpace(response.Content.Token))
                return new WebResponse<TokenDto> { ErrorMessage = "Login response contained no token.", StatusCode = response.StatusCode };

            _authToken = response.Content.Token;
            PlayerPrefs.SetString(PREFSKEY_AUTH_TOKEN, _authToken);
            IsAuthenticated = true;
            return response;
        }

        public void Logout()
        {
            PlayerPrefs.DeleteKey(PREFSKEY_AUTH_TOKEN);
            OverrideAuthToken(string.Empty);
        }

        public Task<WebResponse<List<AssetDto>>> GetAllAssets()
        {
            var request = UnityWebRequest.Get($"{_endpoint}/assets");
            return NebulaHttp.Send<List<AssetDto>>(request, _authToken);
        }

        public Task<WebResponse<AssetDto>> GetAsset(string assetId)
        {
            var request = UnityWebRequest.Get($"{_endpoint}/assets/{assetId}");
            return NebulaHttp.Send<AssetDto>(request, _authToken);
        }
    }
}
