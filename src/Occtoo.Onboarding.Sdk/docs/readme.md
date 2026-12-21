# OnboardingServiceClient 
Wrapped [HttpClient](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient?view=net-8.0) used to call [onboard data to Occtoo](https://docs.occtoo.com/docs/get-started/provide-data).



# Gettings started with Onboarding Service Client
* Open your solution and add the package through nuget.
* Create a instance of the OnboardingServiceClient and provide your Provider-Id and -Secret.

    (Follow [these steps](https://docs.occtoo.com/docs/get-started/provide-data#12-create-data-provider) to setup your Provider, if you do not have one.)
* Call one of the four overloads of StartEntityImportAsync

## Quick Start Example
```cs
private readonly string dataProviderId = config["providerid"];
private readonly string dataProviderSecret= config["providersecret"];
private readonly string dataSource = "MyFirstOcctoDataSource";

static async Task Main(string[] args)
{
    var enties = new List<DynamicEntity>
    {
        new DynamicEntity
        {
            Key = "1",
            Properties= {new DynamicProperty { Id= "name", Value = "number one" }}
        },
        new DynamicEntity
        {
            Key = "2",
            Properties= {new DynamicProperty { Id= "name", Value = "number two" }}
        }
    };

    var onboardingServliceClient = new OnboardingServiceClient(dataProviderId, dataProviderSecret);
    var response = await onboardingServliceClient.StartEntityImportAsync(dataSource, enties);
    if(response.StatusCode == 202)
    {
        // Data was onboarded!
    }
}
```

## Request timeout
Every call has a deadline covering the whole request, retries included. By default that is whatever
[`HttpClient`](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.timeout) uses -
100 seconds - and the SDK does not override it.

That is not much for a large media upload, so set your own:

```cs
var onboardingServliceClient = new OnboardingServiceClient(
    dataProviderId,
    dataProviderSecret,
    TimeSpan.FromMinutes(30));
```

Clients asking for the same timeout share one underlying `HttpClient`, so creating several is cheap.
Pass `Timeout.InfiniteTimeSpan` to drop the deadline altogether and control it through the
`cancellationToken` parameter instead.

A request that outlasts its deadline fails with `A task was canceled.`, and the status code that caused
it cannot be recovered from that - so if you see it, suspect the timeout first.

### Just the uploads
Media uploads are usually the only calls that need longer, so they take a deadline of their own rather
than forcing you to widen it for every call the client makes:

```cs
await onboardingServliceClient.UploadFileAsync(
    content,
    metadata,
    uploadTimeout: TimeSpan.FromMinutes(10));
```

This one covers the upload as a whole - the creation request and every 4 MB chunk after it - rather than
each request separately, and it replaces the client timeout for the duration rather than layering under
it. `UploadFile`, `UploadFileIfNotExist` and `UploadFileIfNotExistAsync` take it too.

> **Uploading from .NET Framework?** `ServicePointManager` caps outbound connections at two per host by
> default, and time spent waiting for a free connection counts against the deadline. Raise
> `ServicePointManager.DefaultConnectionLimit` if you upload files concurrently.

[Code repository on github](https://github.com/Occtoo/Occtoo.Onboarding.Sdk)

## Release Notes 3.1.1
Fixes media uploads failing on .NET Framework with "The given header was not found.":
* Upload chunks are sent as `PATCH`. They were sent as lowercase `patch`, which .NET Framework puts on
  the wire as written and which Cloudflare in front of ingest.occtoo.com rejects with a 400 before the
  request reaches ingest. Modern .NET clients already sent `PATCH` and are unaffected.
* A failed chunk now returns an error result with the status code and the start of the body the server
  sent, e.g. `Upload chunk at offset 0 failed with 400 Bad Request: ...`. It used to throw "The given
  header was not found." because the response was read for `Upload-Offset` without checking its status.
* A chunk answered without a valid `Upload-Offset` header returns an error result with status 500
  instead of throwing.

Uploads that already failed this way stay at zero bytes, and a new upload with the same unique
identifier is still refused with "already exists". Upgrading does not finish them.

## Release Notes 3.1.0
Fixes uploads failing with "A task was canceled.":
* The request timeout can now be set per client through a new constructor overload. Callers that do not
  set one keep HttpClient's default of 100 seconds, unchanged.
* Media uploads additionally take an `uploadTimeout` covering the whole upload, so a slow file does not
  mean widening the deadline for every other call.
* Retries are limited to transient failures - connection errors, 5xx, 408 and 429 - instead of every
  non-success status, so a 400 or a 409 comes back on the first attempt with its status intact.
* Each retry sends its own copy of the request. A retry previously reused a request whose content stream
  the first attempt had already consumed, which resent an empty body.
* Dispose no longer disposes the HttpClient shared by every client in the process.

## Release Notes 2.0.2
Bugfix for GetFileFromUniqueIdAsync to return 404 instead of 202 when no file found.