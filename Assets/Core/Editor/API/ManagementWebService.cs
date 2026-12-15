using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Threading.Tasks;
using Nebula.Editor.API.Dtos.Requests;
using Nebula.Editor.API.Dtos.Responses;
using Nebula.Shared.API;
using UnityEngine;
using UnityEngine.Networking;

namespace Nebula.Editor.API
{
    public class ManagementWebService
    {
        private readonly string _apiKey;
        private readonly string _endpoint;

        public ManagementWebService(string baseUrl, string apiKey)
        {
            _apiKey = apiKey;
            _endpoint = baseUrl.TrimEnd('/') + "/manage";
        }

        public Task<WebResponse<List<AssetContainerDto>>> GetAllContainer() => GetAllContainers();

        public Task<WebResponse<List<AssetContainerDto>>> GetAllContainers()
        {
            var request = UnityWebRequest.Get($"{_endpoint}/container");
            return NebulaHttp.Send<List<AssetContainerDto>>(request, _apiKey);
        }

        public Task<WebResponse<AssetContainerDto>> GetContainer(string containerId)
        {
            var request = UnityWebRequest.Get($"{_endpoint}/container/{containerId}");
            return NebulaHttp.Send<AssetContainerDto>(request, _apiKey);
        }

        public Task<WebResponse<AssetContainerDto>> CreateNewContainer(CreateContainerDto dto)
        {
            var form = new WWWForm();
            form.AddField(nameof(dto.Name), dto.Name);

            var request = UnityWebRequest.Post($"{_endpoint}/container", form);
            return NebulaHttp.Send<AssetContainerDto>(request, _apiKey);
        }

        public Task<WebResponse<ReleaseDto>> GetRelease(string containerId, string releaseId)
        {
            var request = UnityWebRequest.Get($"{_endpoint}/container/{containerId}/releases/{releaseId}");
            return NebulaHttp.Send<ReleaseDto>(request, _apiKey);
        }

        public Task<WebResponse<List<ReleaseDto>>> GetReleases(string containerId)
        {
            var request = UnityWebRequest.Get($"{_endpoint}/container/{containerId}/releases");
            return NebulaHttp.Send<List<ReleaseDto>>(request, _apiKey);
        }

        public Task<WebResponse<ReleaseDto>> AddRelease(string containerId, UploadReleaseDto dto)
        {
            var form = new WWWForm();
            form.AddField(nameof(dto.Notes), dto.Notes);

            var request = UnityWebRequest.Post($"{_endpoint}/container/{containerId}/releases", form);
            return NebulaHttp.Send<ReleaseDto>(request, _apiKey);
        }

        internal async Task<WebResponse<ReleaseDto>> AppendPackageFile(string containerId, string releaseId,
            string archive, RuntimePlatform platform)
        {
            var boundary = "Nebula" + System.Guid.NewGuid().ToString("N");
            var body = archive + "." + boundary;
            try
            {
                await Task.Run(() => WriteMultipart(archive, body, platform, boundary));
                var url = $"{_endpoint}/container/{containerId}/releases/{releaseId}/packages";
                var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST,
                    new DownloadHandlerBuffer(), new UploadHandlerFile(body));
                request.SetRequestHeader("Content-Type", "multipart/form-data; boundary=" + boundary);
                return await NebulaHttp.Send<ReleaseDto>(request, _apiKey);
            }
            finally
            {
                File.Delete(body);
            }
        }

        // v1 expects multipart. Keep only the framing and a fixed copy buffer in memory.
        internal static void WriteMultipart(string archive, string body, RuntimePlatform platform, string boundary)
        {
            using var input = File.OpenRead(archive);
            using var output = new FileStream(body, FileMode.CreateNew, FileAccess.Write);
            void Write(string value)
            {
                var bytes = Encoding.ASCII.GetBytes(value);
                output.Write(bytes, 0, bytes.Length);
            }
            Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"PackagePlatform\"\r\n\r\n{platform}\r\n");
            Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"FileMain\"; filename=\"package.zip\"\r\n");
            Write("Content-Type: application/zip\r\n\r\n");
            input.CopyTo(output, 65536);
            Write($"\r\n--{boundary}--\r\n");
        }

        public Task<WebResponse<ReleaseDto>> AppendPackage(string containerId, string releaseId, UploadPackageDto dto)
        {
            var form = new WWWForm();
            form.AddBinaryData(nameof(dto.FileMain), dto.FileMain);
            form.AddField(nameof(dto.PackagePlatform), dto.PackagePlatform);

            var request = UnityWebRequest.Post($"{_endpoint}/container/{containerId}/releases/{releaseId}/packages", form);
            return NebulaHttp.Send<ReleaseDto>(request, _apiKey);
        }

        public Task<WebResponse> UpdateReleaseChannelSlot(string containerId, ReleaseChannel channel, string releaseId)
        {
            var form = new WWWForm();
            var request = UnityWebRequest.Post($"{_endpoint}/container/{containerId}/slot/{channel}/{releaseId}", form);
            return NebulaHttp.Send(request, _apiKey);
        }

        public Task<WebResponse> UpdateContainerMeta(string containerId, UpdateContainerMetaDto dto)
        {
            var form = new WWWForm();
            foreach (var entry in dto.Meta)
            {
                form.AddField($"{nameof(UpdateContainerMetaDto.Meta)}[{entry.Key}]", entry.Value);
            }

            var request = UnityWebRequest.Post($"{_endpoint}/container/{containerId}/meta", form);
            return NebulaHttp.Send(request, _apiKey);
        }

        public Task<WebResponse> UpdateContainerAccessGroups(string containerId, UpdateContainerAccessGroupsDto dto)
        {
            var form = new WWWForm();
            // ASP.NET Core binds a form collection from repeated keys.
            foreach (var group in dto.AccessGroups)
                form.AddField(nameof(dto.AccessGroups), group);
            var request = UnityWebRequest.Post($"{_endpoint}/container/{containerId}/access", form);
            return NebulaHttp.Send(request, _apiKey);
        }
    }
}
