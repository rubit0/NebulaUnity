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
                if (!result.IsSuccess) return WebResponse<T>.Failed(result.ErrorMessage);

                try
                {
                    var content = JsonConvert.DeserializeObject<T>(request.downloadHandler.text);
                    return content is null
                        ? WebResponse<T>.Failed("Nebula returned an empty response.")
                        : WebResponse<T>.Success(content);
                }
                catch (JsonException)
                {
                    return WebResponse<T>.Failed("Nebula returned invalid JSON.");
                }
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
            return request.result == UnityWebRequest.Result.Success
                ? WebResponse.Success()
                : WebResponse.Failed(request.error);
        }
    }
}
