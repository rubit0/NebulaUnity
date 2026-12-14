using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Networking;

namespace Nebula.Shared.API
{
    public static class NebulaHttp
    {
        public static async Task<WebResponse<T>> Send<T>(UnityWebRequest request, string token = null)
        {
            using (request)
            {
                var result = await Execute(request, token);
                if (!result.IsSuccess)
                    return new WebResponse<T> { ErrorMessage = result.ErrorMessage, StatusCode = result.StatusCode };

                WebResponse<T> response;
                try
                {
                    var content = JsonConvert.DeserializeObject<T>(request.downloadHandler.text);
                    response = content is null
                        ? WebResponse<T>.Failed("Nebula returned an empty response.")
                        : WebResponse<T>.Success(content);
                }
                catch (JsonException)
                {
                    response = WebResponse<T>.Failed("Nebula returned invalid JSON.");
                }
                response.StatusCode = result.StatusCode;
                return response;
            }
        }

        public static async Task<WebResponse> Send(UnityWebRequest request, string token)
        {
            using (request)
                return await Execute(request, token);
        }

        private static async Task<WebResponse> Execute(UnityWebRequest request, string token)
        {
            if (!string.IsNullOrEmpty(token))
                request.SetRequestHeader("Authorization", $"Bearer {token}");

            await request.SendWebRequest();
            var response = request.result == UnityWebRequest.Result.Success
                ? WebResponse.Success()
                : WebResponse.Failed(request.error);
            response.StatusCode = request.responseCode;
            return response;
        }
    }
}
