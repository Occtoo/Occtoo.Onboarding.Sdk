using CSharpFunctionalExtensions;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json;
using Occtoo.Onboarding.Sdk.Models;
using Polly;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reactive.Linq;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace Occtoo.Onboarding.Sdk
{
    public class OnboardingServiceClient : IOnboardingServiceClient, IDisposable
    {
        // Used when the caller does not ask for a particular deadline. Its Timeout is left at whatever
        // HttpClient defaults to, which keeps the SDK's long-standing behaviour for existing callers.
        private static readonly HttpClient defaultHttpClient = CreateHttpClient(null);

        // HttpClient.Timeout is fixed once an instance has sent its first request, so a caller-supplied
        // timeout needs a client of its own. Giving every OnboardingServiceClient its own client would
        // exhaust sockets, so clients are pooled by the one thing that distinguishes them and shared by
        // every instance asking for the same deadline.
        private static readonly ConcurrentDictionary<TimeSpan, HttpClient> httpClients =
            new ConcurrentDictionary<TimeSpan, HttpClient>();

        private readonly HttpClient httpClient;
        private readonly string cachekey = "token";
        private readonly string dataProviderId;
        private readonly string dataProviderSecret;
        private readonly IMemoryCache cache;
        private bool disposed;

        /// <summary>
        /// Creates a client whose requests use HttpClient's own default timeout of 100 seconds.
        /// </summary>
        /// <remarks>
        /// That deadline covers a whole request, and because the retry handler sits inside the pipeline it is
        /// shared with every retry the client makes. A request that outlasts it fails with a bare "A task was
        /// canceled." from which the originating status code cannot be recovered. Uploading large media, or
        /// uploading concurrently from .NET Framework where ServicePointManager allows only two connections
        /// per host, can outlast 100 seconds - prefer the overload taking a timeout for that kind of work.
        /// </remarks>
        public OnboardingServiceClient(string dataProviderId, string dataProviderSecret)
            : this(dataProviderId, dataProviderSecret, defaultHttpClient)
        {
        }

        /// <summary>
        /// Creates a client whose requests use <paramref name="requestTimeout"/> rather than HttpClient's
        /// default. The deadline covers one whole request including any retries the client makes internally,
        /// so leave room for those when choosing a value. Pass <see cref="Timeout.InfiniteTimeSpan"/> to rely
        /// on cancellation tokens alone.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="requestTimeout"/> is zero or negative and is not <see cref="Timeout.InfiniteTimeSpan"/>.
        /// </exception>
        public OnboardingServiceClient(string dataProviderId, string dataProviderSecret, TimeSpan requestTimeout)
            : this(dataProviderId, dataProviderSecret, ClientFor(requestTimeout))
        {
        }

        private OnboardingServiceClient(string dataProviderId, string dataProviderSecret, HttpClient httpClient)
        {
            this.dataProviderId = dataProviderId;
            this.dataProviderSecret = dataProviderSecret;
            this.httpClient = httpClient;
            cache = new MemoryCache(new MemoryCacheOptions());
        }

        private static HttpClient ClientFor(TimeSpan requestTimeout)
        {
            ValidateTimeout(requestTimeout, nameof(requestTimeout));

            return httpClients.GetOrAdd(requestTimeout, timeout => CreateHttpClient(timeout));
        }

        private static void ValidateTimeout(TimeSpan timeout, string parameterName)
        {
            if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(parameterName, timeout,
                    "Timeout must be positive, or Timeout.InfiniteTimeSpan for no timeout.");
            }
        }

        // A per-call deadline has to be the only deadline in play, so those requests go out on a client
        // carrying no timeout of its own. Otherwise the client's own timeout - 100 seconds for a client
        // built without one - would cut the upload short well before the caller's deadline did.
        private static HttpClient UntimedClient => ClientFor(Timeout.InfiniteTimeSpan);

        private static HttpClient CreateHttpClient(TimeSpan? requestTimeout)
        {
            var client = new HttpClient(new HttpRetryMessageHandler(new HttpClientHandler()))
            {
                BaseAddress = new Uri("https://ingest.occtoo.com")
            };

            if (requestTimeout.HasValue)
            {
                client.Timeout = requestTimeout.Value;
            }

            return client;
        }

        public StartImportResponse StartEntityImport(string dataSource, IReadOnlyList<DynamicEntity> entities, string token = null, Guid? correlationId = null, CancellationToken? cancellationToken = null)
        {
            return StartEntityImportAsync(dataSource, entities, token, correlationId, cancellationToken).GetAwaiter().GetResult();
        }

        public async Task<StartImportResponse> StartEntityImportAsync(string dataSource, IReadOnlyList<DynamicEntity> entities, string token = null, Guid? correlationId = null, CancellationToken? cancellationToken = null)
        {
            var validEntities = ValidateParametes(dataSource, entities, cancellationToken);
            CancellationToken valueOrDefaultCancelToken = cancellationToken.GetValueOrDefault();
            if (string.IsNullOrWhiteSpace(token))
            {
                token = await GetTokenThroughCache(valueOrDefaultCancelToken);
            }

            var response = await EntityImportAsync(dataSource, validEntities, token, valueOrDefaultCancelToken, correlationId);
            return response;
        }

        public string GetToken(CancellationToken? cancellationToken = null)
        {
            return GetTokenAsync(cancellationToken).GetAwaiter().GetResult();
        }

        public async Task<string> GetTokenAsync(CancellationToken? cancellationToken = null)
        {
            CancellationToken valueOrDefaultCancelToken = cancellationToken.GetValueOrDefault();
            var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "dataProviders/tokens")
            {
                Content = new StringContent(JsonConvert.SerializeObject(new
                {
                    id = dataProviderId,
                    secret = dataProviderSecret
                }), Encoding.UTF8, "application/json")
            };
            var tokenResponse = await httpClient.SendAsync(tokenRequest, valueOrDefaultCancelToken);
            if (!tokenResponse.IsSuccessStatusCode)
            {
                throw new ArgumentException("Couldn't obtain a token please check your dataprovider details");
            }

            var tokenResponseContent = await tokenResponse.Content.ReadAsStringAsync();
            var tokenDocument = JsonConvert.DeserializeObject<TokenResponse>(tokenResponseContent);
            return tokenDocument.result.accessToken;
        }

        public ApiResult<MediaFileDto> GetFile(string fileId, string token = null, CancellationToken? cancellationToken = null)
        {
            return GetFileAsync(fileId, token, cancellationToken).GetAwaiter().GetResult();
        }

        public async Task<ApiResult<MediaFileDto>> GetFileAsync(string fileId, string token = null, CancellationToken? cancellationToken = null)
        {
            CancellationToken valueOrDefaultCancelToken = cancellationToken.GetValueOrDefault();
            if (string.IsNullOrEmpty(token))
            {
                token = await GetTokenThroughCache(valueOrDefaultCancelToken);
            }

            var message = new HttpRequestMessage(HttpMethod.Get, $"media/files/{fileId}")
            {
                Headers =
                {
                    { "Authorization", $"Bearer {token}" }
                }
            };
            var response = await httpClient.SendAsync(message, valueOrDefaultCancelToken);
            return await GetApiResultFromResponse<MediaFileDto>(response);
        }

        public ApiResult<MediaFileDto> GetFileFromUniqueId(string UniqueIdentifier, string token = null, CancellationToken? cancellationToken = null)
        {
            return GetFileFromUniqueIdAsync(UniqueIdentifier, token, cancellationToken).GetAwaiter().GetResult();
        }

        public async Task<ApiResult<MediaFileDto>> GetFileFromUniqueIdAsync(string UniqueIdentifier, string token = null, CancellationToken? cancellationToken = null)
        {
            var mediaFileDto = new MediaFileDto();
            var response = await GetFilesBatchAsync(new List<string> { UniqueIdentifier }, token, cancellationToken);
            if(response.Errors.Any())
            {
                return new ApiResult<MediaFileDto>
                {
                    Errors = response.Errors,
                    StatusCode = response.StatusCode,
                    Result = mediaFileDto
                };
            }

            if (response.Result.Failures.Any())
            {
                return new ApiResult<MediaFileDto>
                {
                    Errors = new Error[] { new Error("MediaFile not found in tenant") },
                    StatusCode = 404,
                    Result = mediaFileDto
                };
            }

            return new ApiResult<MediaFileDto>
            {
                Errors = response.Errors,
                StatusCode = response.StatusCode,
                Result = response.Result.Succeeded.First().Value
            };
        }

        public ApiResult<PartialSuccessResponse<string, MediaFileDto, Error>> GetFilesBatch(List<string> uniqueIdentifiers, string token = null, CancellationToken? cancellationToken = null)
        {
            return GetFilesBatchAsync(uniqueIdentifiers, token, cancellationToken).GetAwaiter().GetResult();
        }

        public async Task<ApiResult<PartialSuccessResponse<string, MediaFileDto, Error>>> GetFilesBatchAsync(List<string> uniqueIdentifiers, string token = null, CancellationToken? cancellationToken = null)
        {
            var content = new GetMediaByUniqueIdentifiers { UniqueIdentifiers = uniqueIdentifiers };
            CancellationToken valueOrDefaultCancelToken = cancellationToken.GetValueOrDefault();
            if (string.IsNullOrEmpty(token))
            {
                token = await GetTokenThroughCache(valueOrDefaultCancelToken);
            }

            var message = new HttpRequestMessage(HttpMethod.Post, "media/files/batch")
            {
                Headers =
                {
                    { "Authorization", $"Bearer {token}" },
                },
                Content = new StringContent(JsonConvert.SerializeObject(content), Encoding.UTF8, "application/json")
            };
            var response = await httpClient.SendAsync(message, valueOrDefaultCancelToken);
            return await GetApiResultFromResponse<PartialSuccessResponse<string, MediaFileDto, Error>>(response); ;
        }

        public ApiResult<PartialSuccessResponse<string, UploadDto, Error>> UploadFromLinks(List<FileUploadFromLink> links, string token = null, CancellationToken? cancellationToken = null)
        {
            return UploadFromLinksAsync(links, token, cancellationToken).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Initiates asynchronous upload of files using URL to them. 
        /// Since the upload is asynchronous the client should periodiacally 
        /// check it's state using GetUploadStatusAsync method.
        /// Will skip file if UniqueIdentifier on the file already exists.
        /// </summary>
        /// <param name="links">List of links to upload</param>
        /// <param name="cancellationToken">Own cancellation token can be provided</param>
        /// <returns></returns>
        public async Task<ApiResult<PartialSuccessResponse<string, UploadDto, Error>>> UploadFromLinksAsync(List<FileUploadFromLink> links, string token = null, CancellationToken? cancellationToken = null)
        {
            var content = new UploadLinksRequest(links);
            CancellationToken valueOrDefaultCancelToken = cancellationToken.GetValueOrDefault();
            if (string.IsNullOrEmpty(token))
            {
                token = await GetTokenThroughCache(valueOrDefaultCancelToken);
            }

            var message = new HttpRequestMessage(HttpMethod.Put, "media/uploads/links")
            {
                Headers =
                {
                    { "Authorization", $"Bearer {token}" },
                },
                Content = new StringContent(JsonConvert.SerializeObject(content), Encoding.UTF8, "application/json")
            };
            var response = await httpClient.SendAsync(message, valueOrDefaultCancelToken);
            return await GetApiResultFromResponse<PartialSuccessResponse<string, UploadDto, Error>>(response);
        }

        public ApiResult<MediaFileDto> UploadFromLink(FileUploadFromLink link, string token = null, CancellationToken? cancellationToken = null)
        {
            return UploadFromLinkAsync(link, token, cancellationToken).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Initiates asynchronous upload of a file using the URL to it. 
        /// Will skip file if UniqueIdentifier on the file already exists.
        /// </summary>
        /// <param name="link">link to upload</param>
        /// <param name="cancellationToken">Own cancellation token can be provided</param>
        /// <returns></returns>
        public async Task<ApiResult<MediaFileDto>> UploadFromLinkAsync(FileUploadFromLink link, string token = null, CancellationToken? cancellationToken = null)
        {
            if (string.IsNullOrWhiteSpace(link.UniqueIdentifier))
            {
                return new ApiResult<MediaFileDto> { StatusCode = 400, Errors = new Error[1] { new Error("UniqueIdentifyer can not be null or empty") } };
            }

            var uploadResponse = await UploadFromLinksAsync(new List<FileUploadFromLink> { link }, token, cancellationToken);
            if (uploadResponse.StatusCode != 202)
            {
                return new ApiResult<MediaFileDto> { StatusCode = uploadResponse.StatusCode, Errors = uploadResponse.Errors };
            }

            var fileRequest = await GetFileFromUniqueIdAsync(link.UniqueIdentifier, token, cancellationToken);
            if (fileRequest.StatusCode != 200)
            {
                return new ApiResult<MediaFileDto> { StatusCode = fileRequest.StatusCode, Errors = fileRequest.Errors };
            }

            return fileRequest;
        }

        public ApiResult<UploadDto> GetUploadStatus(string uploadId, string token = null, CancellationToken? cancellationToken = null)
        {
            return GetUploadStatusAsync(uploadId, token, cancellationToken).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Retrieves the upload information and state using the upload id
        /// </summary>
        /// <param name="uploadId">Id of the upload to check</param>
        /// <param name="cancellationToken">Own cancellation token can be provided</param>
        /// <returns></returns>
        public async Task<ApiResult<UploadDto>> GetUploadStatusAsync(string uploadId, string token = null, CancellationToken? cancellationToken = null)
        {
            CancellationToken valueOrDefaultCancelToken = cancellationToken.GetValueOrDefault();
            if (string.IsNullOrEmpty(token))
            {
                token = await GetTokenThroughCache(valueOrDefaultCancelToken);
            }

            var message = new HttpRequestMessage(HttpMethod.Get, $"media/uploads/{uploadId}")
            {
                Headers =
                {
                    { "Authorization", $"Bearer {token}" }
                }
            };
            var response = await httpClient.SendAsync(message, valueOrDefaultCancelToken);
            return await GetApiResultFromResponse<UploadDto>(response);
        }

        public ApiResult DeleteFile(string fileId, string token = null, CancellationToken? cancellationToken = null)
        {
            return DeleteFileAsync(fileId, token, cancellationToken).GetAwaiter().GetResult();
        }

        public async Task<ApiResult> DeleteFileAsync(string fileId, string token = null, CancellationToken? cancellationToken = null)
        {
            CancellationToken valueOrDefaultCancelToken = cancellationToken.GetValueOrDefault();
            if (string.IsNullOrEmpty(token))
            {
                token = await GetTokenThroughCache(valueOrDefaultCancelToken);
            }

            var message = new HttpRequestMessage(HttpMethod.Delete, $"media/files/{fileId}")
            {
                Headers =
                {
                    { "Authorization", $"Bearer {token}" }
                }
            };
            var response = await httpClient.SendAsync(message, valueOrDefaultCancelToken);
            if (response.IsSuccessStatusCode)
            {
                return new ApiResult
                {
                    StatusCode = (int)response.StatusCode
                };
            }
            else
            {
                var apiResult = JsonConvert.DeserializeObject<ApiResult>(await response.Content.ReadAsStringAsync());
                if (apiResult == null)
                {
                    return new ApiResult { StatusCode = 404 };
                }

                return apiResult;
            }
        }

        /// <inheritdoc cref="UploadFileAsync"/>
        public ApiResult<MediaFileDto> UploadFile(Stream content, UploadMetadata metadata, string token = null, CancellationToken? cancellationToken = null, TimeSpan? uploadTimeout = null)
        {
            return UploadFileAsync(content, metadata, token, cancellationToken, uploadTimeout).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Uploads <paramref name="content"/> as a new media file.
        /// </summary>
        /// <param name="uploadTimeout">
        /// Deadline for the upload as a whole - the creation request and every chunk after it. Left null,
        /// the client's own timeout applies instead, which is HttpClient's 100 seconds unless the client was
        /// built with one, and which counts per request rather than over the upload. A value here replaces
        /// that: the requests go out on a client carrying no timeout of its own, so nothing cuts the upload
        /// short before this deadline does. Pass <see cref="Timeout.InfiniteTimeSpan"/> for no deadline.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="uploadTimeout"/> is zero or negative and is not <see cref="Timeout.InfiniteTimeSpan"/>.
        /// </exception>
        public async Task<ApiResult<MediaFileDto>> UploadFileAsync(Stream content, UploadMetadata metadata, string token = null, CancellationToken? cancellationToken = null, TimeSpan? uploadTimeout = null)
        {
            if (!uploadTimeout.HasValue)
            {
                return await UploadFileAsync(content, metadata, token, cancellationToken.GetValueOrDefault(), httpClient);
            }

            ValidateTimeout(uploadTimeout.Value, nameof(uploadTimeout));

            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken.GetValueOrDefault()))
            {
                // CancelAfter treats InfiniteTimeSpan as "never", which is exactly what that value should mean.
                deadline.CancelAfter(uploadTimeout.Value);
                return await UploadFileAsync(content, metadata, token, deadline.Token, UntimedClient);
            }
        }

        private async Task<ApiResult<MediaFileDto>> UploadFileAsync(Stream content, UploadMetadata metadata, string token, CancellationToken cancellationToken, HttpClient client)
        {
            var fileResponse = await CreateFileAsync(client, (int)metadata.Size, UploadMetadata.Serialize(metadata).Value, token, cancellationToken);
            if (!fileResponse.IsSuccessStatusCode)
            {
                return new ApiResult<MediaFileDto>
                {
                    Errors = new Error[1] { new Error(await fileResponse.Content.ReadAsStringAsync()) },
                    StatusCode = 409
                };
            }

            var fileId = GetFileId(fileResponse);
            if (fileId.IsFailure)
            {
                return new ApiResult<MediaFileDto>
                {
                    Errors = new Error[1] { fileId.Error },
                    StatusCode = 500
                };
            }

            Progress uploadResponse;
            try
            {
                uploadResponse = await CreateObservableUpload(client, fileId.Value, content, 0L, token, cancellationToken).LastOrDefaultAsync();
            }
            catch (UploadChunkFailedException ex)
            {
                // The upload now exists on the server with only part of the file, so the caller gets the
                // status ingest (or whatever sat in front of it) actually answered, not a generic failure.
                return new ApiResult<MediaFileDto>
                {
                    Errors = new Error[1] { new Error(ex.Message) },
                    StatusCode = ex.StatusCode
                };
            }

            if (!uploadResponse.IsCompleted)
            {
                return new ApiResult<MediaFileDto>
                {
                    Errors = new Error[1] { new Error($"Could only complete {uploadResponse.CompletedPercentage} percentage of the file.") },
                    StatusCode = 500
                };
            }

            return await GetFileAsync(fileId.Value, token, cancellationToken);
        }

        /// <inheritdoc cref="UploadFileAsync"/>
        public ApiResult<MediaFileDto> UploadFileIfNotExist(Stream content, UploadMetadata metadata, string token = null, CancellationToken? cancellationToken = null, TimeSpan? uploadTimeout = null)
        {
            return UploadFileIfNotExistAsync(content, metadata, token, cancellationToken, uploadTimeout).GetAwaiter().GetResult();
        }

        /// <inheritdoc cref="UploadFileAsync"/>
        public async Task<ApiResult<MediaFileDto>> UploadFileIfNotExistAsync(Stream content, UploadMetadata metadata, string token = null, CancellationToken? cancellationToken = null, TimeSpan? uploadTimeout = null)
        {
            if (string.IsNullOrWhiteSpace(metadata.UniqueIdentifier))
            {
                return new ApiResult<MediaFileDto> { StatusCode = 400, Errors = new Error[1] { new Error("UniqueIdentifyer can not be null or empty") } };
            }

            var uploadResponse = await UploadFileAsync(content, metadata, token, cancellationToken, uploadTimeout);
            if (uploadResponse.StatusCode == 409) //File already exist
            {
                var fileRequest = await GetFileFromUniqueIdAsync(metadata.UniqueIdentifier, token, cancellationToken);
                if (fileRequest.StatusCode != 200)
                {
                    return new ApiResult<MediaFileDto> { StatusCode = fileRequest.StatusCode, Errors = fileRequest.Errors };
                }

                return fileRequest;
            }

            return uploadResponse;
        }

        private static async Task<ApiResult<T>> GetApiResultFromResponse<T>(HttpResponseMessage response)
        {
            var apiResult = new ApiResult<T>();
            if (!response.IsSuccessStatusCode)
            {
                // Getting html back in the content here so we set the apiResult ourselves
                apiResult.Errors = new Error[] { new Error("Web server received an invalid response while acting as a gateway or proxy server.") };
            }
            else
            {
                apiResult = JsonConvert.DeserializeObject<ApiResult<T>>(await response.Content.ReadAsStringAsync());
            }

            apiResult.StatusCode = (int)response.StatusCode;
            return apiResult;
        }

        private async Task<StartImportResponse> EntityImportAsync(string dataSource, IEnumerable<DynamicEntity> validEntities, string token, CancellationToken cancellationToken, Guid? correlationId = null)
        {
            string requestUri = $"import/{dataSource}";
            if (correlationId.HasValue && correlationId != default(Guid))
            {
                requestUri += $"?correlationId={correlationId.Value}";
            }

            var ingestRequest = new HttpRequestMessage(HttpMethod.Post, requestUri);
            ingestRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            ingestRequest.Content = new StringContent(JsonConvert.SerializeObject(new
            {
                Entities = validEntities
            }), Encoding.UTF8, "application/json");
            var ingestResponse = await httpClient.SendAsync(ingestRequest, cancellationToken);
            if (!ingestResponse.IsSuccessStatusCode)
            {
                switch (ingestResponse.StatusCode)
                {
                    case HttpStatusCode.Unauthorized:
                    case HttpStatusCode.Forbidden:
                        throw new UnauthorizedAccessException(ingestResponse.ReasonPhrase + ". Check your dataprovider details and datasource name");
                }
            }

            var responseContent = await ingestResponse.Content.ReadAsStringAsync();
            var response = new StartImportResponse
            {
                Result = JsonConvert.DeserializeObject<ImportBatchResult>(responseContent),
                StatusCode = (int)ingestResponse.StatusCode,
                Message = ingestResponse.ReasonPhrase
            };

            return response;
        }

        private async Task<string> GetTokenThroughCache(CancellationToken cancellationToken)
        {
            if (cache.TryGetValue<string>(cachekey, out var token))
            {
                return token;
            }

            token = await GetTokenAsync(cancellationToken);
            cache.Set(cachekey, token, DateTime.UtcNow.AddMinutes(59)); // Store data in the cache for 59 minutes from now
            return token;
        }

        private static IEnumerable<DynamicEntity> ValidateParametes(string dataSource, IReadOnlyList<DynamicEntity> entities, CancellationToken? cancellationToken)
        {
            if (entities == null)
            {
                throw new ArgumentNullException(nameof(entities));
            }

            if (string.IsNullOrWhiteSpace(dataSource))
            {
                throw new ArgumentException("Value cannot be null or whitespace.", nameof(dataSource));
            }

            cancellationToken?.ThrowIfCancellationRequested();
            var validEntities = ValidatePayload(entities);
            cancellationToken?.ThrowIfCancellationRequested();
            return validEntities;
        }

        private static IEnumerable<DynamicEntity> ValidatePayload(IEnumerable<DynamicEntity> entities)
        {
            Regex InvalidCharacters = new Regex(@"^[a-zA-Z0-9_-]{1,256}$", RegexOptions.Compiled);
            Regex InvalidCharactersLang = new Regex(@"^[a-zA-Z0-9_-]{1,10}$", RegexOptions.Compiled);

            var validEntitites = entities.Where(e => e != null).Select(e =>
            {
                if (e.Properties == null)
                {
                    e.Properties = new List<DynamicProperty>();
                }

                return e;
            });

            if (validEntitites.Any(e => string.IsNullOrWhiteSpace(e.Key)))
            {
                throw new ArgumentException("Entities must not have null or empty Key identifiers.");
            }

            if (validEntitites.Any(e => !InvalidCharacters.IsMatch(e.Key)))
            {
                throw new ArgumentException("Entities must have Key identifiers containing only letters, digits, underscores, or hyphens and is at most 256 characters long .");
            }

            var groupedEntites = validEntitites.GroupBy(e => e.Key).Where(k => k.Count() > 1);
            if (groupedEntites.Any())
            {
                throw new ArgumentException($"Collection contains duplicate keys: {string.Join(",", groupedEntites.Select(e => e.Key))}.");
            }

            var groupedEntitiesOnProperties = validEntitites.Where(e => e.Properties.GroupBy(p => (p.Id, p.Language)).Any(g => g.Count() > 1));
            if (groupedEntitiesOnProperties.Any())
            {
                throw new ArgumentException($"Entities: {string.Join(",", groupedEntitiesOnProperties.Select(e => e.Key))} contain duplicated properties");
            }

            foreach (var entity in validEntitites)
            {
                foreach (var property in entity.Properties)
                {
                    if (!InvalidCharacters.IsMatch(property.Id))
                    {
                        throw new ArgumentException($"{property.Id} - Entities must have Property identifiers containing only letters, digits, underscores, or hyphens and is at most 256 characters long .");
                    }
                    if (!string.IsNullOrEmpty(property.Language) && !InvalidCharactersLang.IsMatch(property.Language))
                    {
                        throw new ArgumentException($"{property.Language} - Entities must have Property Language containing only letters, digits, underscores, or hyphens and is at most 10 characters long .");
                    }
                }
            }

            return validEntitites;
        }

        #region TUS, open protocol for resumable file uploads https://tus.io/
        /// <summary>
        /// An empty POST request is used to create a new upload resource. 
        /// The Upload-Length header indicates the size of the entire upload in bytes.
        /// </summary>
        /// <param name="contentLength">Length of the upload in bytes</param>
        /// <param name="metadata">
        /// The Upload-Metadata requestand response header MUST consist of one or more comma-separated key-valuepairs. 
        /// The key and value MUST be separated by a space. The key MUST NOTcontain spaces and commas and MUST NOT be empty. 
        /// The key SHOULD be ASCIIencoded and the value MUST be Base64 encoded. All keys MUST be unique. Thevalue MAY be empty. 
        /// In these cases, the space, which would normally separatethe key and the value, MAY be left out. Since metadata can 
        /// contain arbitrarybinary values, Servers SHOULD carefully validate metadata values or sanitizethem before using them 
        /// as header values to avoid header smuggling.
        /// </param>
        /// <param name="cancellationToken">Own cancellation token can be provided</param>
        /// <param name="client">The client to send on, which decides whether a client-level timeout applies</param>
        /// <returns></returns>
        private async Task<HttpResponseMessage> CreateFileAsync(HttpClient client, int contentLength, string metadata, string token = null, CancellationToken? cancellationToken = null)
        {
            CancellationToken valueOrDefaultCancelToken = cancellationToken.GetValueOrDefault();
            if (string.IsNullOrEmpty(token))
            {
                token = await GetTokenThroughCache(valueOrDefaultCancelToken);
            }

            var message = new HttpRequestMessage(HttpMethod.Post, "media/uploads/files")
            {
                Headers =
                {
                    {"Authorization", $"Bearer {token}" },
                    {"Tus-Resumable", "1.0.0"},
                    {"Upload-Length", contentLength.ToString()},
                    {"Upload-Metadata", metadata},
                    {"Upload-Offset", "0"}
                }
            };
            return await client.SendAsync(message, valueOrDefaultCancelToken);
        }

        /// <summary>
        /// All PATCH requests MUST use Content-Type: application/offset+octet-stream, 
        /// otherwise the server SHOULD return a 415 Unsupported Media Type status.'
        /// </summary>
        /// <param name="fileId">Id of the file</param>
        /// <param name="bufferLength">Length of the buffer</param>
        /// <param name="currentOffset">Current offset</param>
        /// <param name="memoryStream">The stream to patch with</param>
        /// <param name="cancellationToken">Own cancellation token can be provided</param>
        /// <param name="client">The client to send on, which decides whether a client-level timeout applies</param>
        /// <returns></returns>
        private async Task<HttpResponseMessage> PatchFileAsync(HttpClient client, string fileId, int bufferLength, long currentOffset, MemoryStream memoryStream, string token = null, CancellationToken? cancellationToken = null)
        {
            CancellationToken valueOrDefaultCancelToken = cancellationToken.GetValueOrDefault();
            if (string.IsNullOrEmpty(token))
            {
                token = await GetTokenThroughCache(valueOrDefaultCancelToken);
            }

            // Uppercase on purpose. .NET Framework sends the method exactly as written, and Cloudflare in front
            // of ingest.occtoo.com rejects any method that is not uppercase with a 400 of its own, before the
            // request reaches ingest. Modern .NET normalises "patch" to "PATCH", which hid this.
            var message = new HttpRequestMessage(new HttpMethod("PATCH"), $"media/uploads/files/{fileId}")
            {
                Headers =
                {
                    {"Authorization", $"Bearer {token}" },
                    {"Tus-Resumable", "1.0.0"},
                    {"Upload-Offset", currentOffset.ToString()},
                },
                Content = new StreamContent(memoryStream, bufferLength)
                {
                    Headers = { { "Content-Type", "application/offset+octet-stream" } }
                }
            };
            return await client.SendAsync(message, valueOrDefaultCancelToken);
        }

        private IObservable<Progress> CreateObservableUpload(HttpClient client, string fileId, Stream content, long offset, string token = null, CancellationToken? cancellationToken = null)
        {
            CancellationToken valueOrDefaultCancelToken = cancellationToken.GetValueOrDefault();
            int chunkSize = 4194304; // 4mb
            long currentOffset = offset;
            var observable = Observable.Create<Progress>(async observer =>
            {
                while (currentOffset < content.Length)
                {
                    var buffer = new byte[Math.Min(chunkSize, content.Length - currentOffset)];
                    var bytesRead = await content.ReadAsync(buffer, 0, buffer.Length, valueOrDefaultCancelToken);
                    HttpResponseMessage patchResponse = await PatchFileAsync(
                        client,
                        fileId,
                        buffer.Length,
                        currentOffset,
                        new MemoryStream(buffer),
                        token,
                        valueOrDefaultCancelToken);
                    currentOffset = await ReadUploadOffset(patchResponse, currentOffset);
                    observer.OnNext(new Progress(content.Length, currentOffset, (currentOffset / content.Length) * 100,
                        content.Length == currentOffset));
                }

                observer.OnCompleted();
            });
            return observable;
        }

        private const int MaxErrorBodyCharacters = 500;

        // A failed chunk used to surface as "The given header was not found." because the offset header was
        // read without looking at the status first. Check the status, then the header, and say which failed.
        private static async Task<long> ReadUploadOffset(HttpResponseMessage response, long sentOffset)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = response.Content == null ? string.Empty : await response.Content.ReadAsStringAsync();
                if (body.Length > MaxErrorBodyCharacters)
                {
                    body = body.Substring(0, MaxErrorBodyCharacters) + "...";
                }

                throw new UploadChunkFailedException(
                    (int)response.StatusCode,
                    $"Upload chunk at offset {sentOffset} failed with {(int)response.StatusCode} {response.ReasonPhrase}: {body}");
            }

            if (!response.Headers.TryGetValues("Upload-Offset", out var values)
                || !long.TryParse(values.FirstOrDefault(), out var offset))
            {
                throw new UploadChunkFailedException(
                    500,
                    $"Upload chunk at offset {sentOffset} returned {(int)response.StatusCode} {response.ReasonPhrase} without a valid Upload-Offset header.");
            }

            return offset;
        }

        private sealed class UploadChunkFailedException : Exception
        {
            public UploadChunkFailedException(int statusCode, string message) : base(message)
            {
                StatusCode = statusCode;
            }

            public int StatusCode { get; }
        }

        private static Result<string, Error> GetFileId(HttpResponseMessage response)
        {
            if (response.Headers.TryGetValues("Location", out var location))
                return location.First().Split('/').Last();
            return Result.Failure<string, Error>(new Error("Upload failed. File creation response does not contain file location in header"));
        }
        #endregion

        // httpClient comes from a pool shared by every instance in the process, so it is deliberately not
        // disposed here. Disposing it would tear down the connection pool for every other instance handed
        // the same client, and on .NET Framework HttpClient.Dispose also cancels every request still in
        // flight - which those callers would see as an unexplained "A task was canceled." on work that had
        // nothing to do with the instance being disposed. The token cache is the only resource an instance
        // actually owns.
        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            cache?.Dispose();
        }
    }
}