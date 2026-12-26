<div align="center">

<img src="assets/icon.png" width="96" alt="" />

# Background Transfer for .NET MAUI

**Uploads and downloads of large files that go on when the app does not.**<br />
In the background, with the screen off, even when the system closes the app: WorkManager on Android, a background `NSURLSession` on iOS and Mac Catalyst.

[![NuGet](https://img.shields.io/nuget/vpre/Plugin.Maui.BackgroundTransfer.svg?label=NuGet&color=5B5BF7)](https://www.nuget.org/packages/Plugin.Maui.BackgroundTransfer/)
[![Downloads](https://img.shields.io/nuget/dt/Plugin.Maui.BackgroundTransfer.svg?label=Downloads&color=5B5BF7)](https://www.nuget.org/packages/Plugin.Maui.BackgroundTransfer/)
[![CI](https://github.com/m1ksoftware/Plugin.Maui.BackgroundTransfer/actions/workflows/ci.yml/badge.svg)](https://github.com/m1ksoftware/Plugin.Maui.BackgroundTransfer/actions/workflows/ci.yml)
![.NET](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4)
![Platforms](https://img.shields.io/badge/platforms-Android%20%7C%20iOS%20%7C%20Mac%20Catalyst-3D3AC4)
[![License: Apache 2.0](https://img.shields.io/badge/license-Apache%202.0-22A06B.svg)](LICENSE)

<img src="assets/cover.png" alt="The showcase app on a Mac with its transfers, and a locked phone with the notifications of those completed" />

</div>

> **This is a preview.** Everything below works and was tried on the Android emulator, the iOS simulator and a Mac; long
> runs on real phones are still to do, and the API may change before 1.0.0. See the [roadmap](#roadmap), and
> [tell us](https://github.com/m1ksoftware/Plugin.Maui.BackgroundTransfer/issues) what you find.

## Contents

- [Why](#why) and [features](#features)
- [Getting started](#getting-started)
- [Forms and resumable uploads](#forms-and-resumable-uploads)
- [Your HTTP client](#your-http-client)
- [Expired tokens](#expired-tokens)
- [Follow the transfers](#follow-the-transfers)
- [Errors and retries](#errors-and-retries)
- [Options](#options)
- [Security](#security)
- [Platform notes](#platform-notes)
- [Showcase app](#showcase-app)
- [Roadmap](#roadmap)
- [Contributing](#contributing), [support the project](#support-the-project), [license](#license)

## Why

An upload started with `HttpClient` stops when the user leaves the app. Moving it to the background is only half of the
work: the other half is what happens when the network drops, the token expires, or the answer never comes.

This library does both. You enqueue a transfer and get its outcome **once**, also if the system had to start your app
again to deliver it. In particular:

- **It keeps the answer of the server**, also of an upload: the response is on a file, e.g. with the id of the document
  just created.
- **It starts again without your app open**: on Android WorkManager runs the queue after the process dies, when the
  network comes back or a pause is over.
- **It tells when a request may have been done**: `RequestFullySent` marks a request sent entirely whose answer was
  lost, and one that cannot be repeated is not sent twice blindly.

## Features

- 📦 **Persistent queue**: the transfers survive the restarts of the app, some at a time (`MaxConcurrentTransfers`)
- 📬 **Outcomes delivered once** to your `ITransferHandler`, also with the app in the background
- 🔑 **Expired tokens renewed**: a 401 asks your app new headers, then the transfer goes on (`ITransferAuthorizer`)
- 🔁 **Retries within a time window**, with a growing pause; the waits for the network start again by themselves
- 🩺 **Errors by kind**: no network, connection lost, timeouts, HTTP status, local file, expired, interrupted
- ⏯️ **Pause, resume, cancel**: a download goes on from the bytes it has, only if the file on the server did not change
- 🧩 **Forms**: `multipart/form-data` uploads with fields, when you ask for them
- ⏩ **Resumable uploads** with the [tus](https://tus.io) protocol, when your server supports it
- 🛠️ **Your HTTP client**: change the handler of Android and the session of iOS and Mac Catalyst
- 💾 **Constant memory**: files are read and written in blocks, whatever their size
- 📈 **Progress** with speed over the last seconds and time left, and `TransferMonitor`, a collection a page can bind
- 🔔 **Notifications** with your texts, written after your code read the response
- 📶 **Metered networks**: keep large files off mobile data, transfer by transfer
- 🧪 **Tested** against real local servers, **.NET 10 (LTS) and .NET 11**

## Getting started

```shell
dotnet add package Plugin.Maui.BackgroundTransfer --prerelease
```

| | Supported |
|---|---|
| .NET | 10 (LTS) and 11, with .NET MAUI 10.0.0 or 11.0.0 and later |
| Android | 7.0 (API 24) and later |
| iOS | 15.0 and later |
| Mac Catalyst | 15.0 (macOS 12) and later with .NET 10, 17.0 (macOS 14) and later with .NET 11 |
| Windows | It builds, and the transfers run only while the app is open: see the [roadmap](#roadmap) |

### 1. Register it

```csharp
// MauiProgram.cs
builder
    .UseMauiApp<App>()
    .UseBackgroundTransfer<MyTransferHandler>(options =>
    {
        options.MaxConcurrentTransfers = 2;
        options.Android.ChannelName = "Transfers";
        options.Android.SmallIcon = "ic_stat_transfer";
    });
```

### 2. Set up the platforms

**Android**: declare the type of the foreground service of WorkManager in `AndroidManifest.xml` (the permissions come
with the library):

```xml
<manifest xmlns:android="http://schemas.android.com/apk/res/android" xmlns:tools="http://schemas.android.com/tools">
  <application>
    <service android:name="androidx.work.impl.foreground.SystemForegroundService"
             android:foregroundServiceType="dataSync" tools:node="merge" />
  </application>
</manifest>
```

**iOS and Mac Catalyst**: hand the events of the background session to the library, in the `AppDelegate.cs` of each:

```csharp
[Export("application:handleEventsForBackgroundURLSession:completionHandler:")]
public void HandleEventsForBackgroundUrl(UIApplication application, string sessionIdentifier, Action completionHandler)
{
    if (!BackgroundTransferPlatform.HandleEventsForBackgroundUrl(sessionIdentifier, completionHandler))
    {
        completionHandler();
    }
}
```

**Mac Catalyst**: an app in the sandbox needs `com.apple.security.network.client` in `Entitlements.plist`.

**All**: ask the permission of the notifications once, e.g. before the first transfer, with
`BackgroundTransferPlatform.RequestNotificationPermissionAsync()`. Without it the transfers work, and their
notifications are not shown.

### 3. Enqueue a transfer

```csharp
// IBackgroundTransferManager from the services of the app
await manager.EnqueueAsync(new TransferRequest("photo-42", TransferKind.Upload, new Uri("https://example.com/photos"))
{
    BodyFilePath = path,
    ContentType = "image/jpeg",
    Headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
    Title = "photo.jpg",
    Metadata = new Dictionary<string, string> { ["item"] = "42" },
});
```

A download is the same with `TransferKind.Download` and a `ResponseFilePath`; it may be a `POST` with a body.

### 4. Get the outcome

```csharp
public sealed class MyTransferHandler(IPhotoStore photos) : ITransferHandler
{
    // Called once per transfer, on a background thread, perhaps with no page on screen
    public async Task<TransferNotification?> OnFinishedAsync(TransferResult result, CancellationToken cancellationToken)
    {
        if (!result.Succeeded)
        {
            return new("Photo not sent", result.Error?.Kind.ToString() ?? "Canceled");
        }

        string answer = await File.ReadAllTextAsync(result.ResponseFilePath!, cancellationToken);
        await photos.MarkSentAsync(result.Request.Metadata["item"], answer);
        return new("Photo sent", result.Request.Title!);
    }
}
```

The notification you return is shown when the app is not on screen; return `null` for none. If your method throws (e.g.
the storage is not ready yet) the outcome is delivered again later, at most 3 times.

> **Forget what ended.** A transfer stays in the queue, with its headers and response, until you call
> `manager.ForgetAsync(id)`: do it when you no longer need them. The id can then be used again.

## Forms and resumable uploads

An upload sends its file as the whole body. Two options of the request change it; without them nothing changes.

### A form (`multipart/form-data`)

```csharp
new TransferRequest("photo-42", TransferKind.Upload, new Uri("https://example.com/photos"))
{
    BodyFilePath = path,
    ContentType = "image/jpeg",               // the type of the file
    Multipart = new MultipartForm             // new() is enough for a field "file" alone
    {
        FileFieldName = "photo",
        Fields = new Dictionary<string, string> { ["album"] = "42" },
    },
}
```

On iOS and Mac Catalyst the body has to be a file, so a copy of yours with the form around it is written first: the device needs the
space for it. The copies waiting to be sent take at most 512 MB together (a larger file goes alone): the next ones are
written while the app runs. On Android the form is built while it is sent.

### A resumable upload (tus)

```csharp
new TransferRequest("video-7", TransferKind.Upload, new Uri("https://example.com/files/"))
{
    BodyFilePath = path,
    ContentType = "video/mp4",
    Resumable = new ResumableUpload(),
}
```

After an interruption, a pause or a restart of the app, the upload goes on from the bytes the server has. The server must
support tus 1.0.0 with the creation extension (tusd, tusdotnet, Cloudflare Stream, Supabase Storage...); `Uri` is where
the uploads are created, and `TransferResult.UploadUri` is the address the server gave to this one.

- `Metadata` goes to the server, with `filename` and `filetype` added when missing.
- `ChunkSize` splits the file in more requests: set it only if a proxy limits their size. On iOS and Mac Catalyst each part after the
  first is started by the app, which the system wakes up when it wants: in the background many parts are slow.
- When an upload goes on, iOS and Mac Catalyst need the space for a copy of the bytes left, within the same 512 MB as the forms.
- A canceled upload is not deleted from the server: it expires with its rules.

## Your HTTP client

```csharp
.UseBackgroundTransfer<MyTransferHandler>(options =>
{
#if IOS || MACCATALYST
    options.Ios.ConfigureSession = session => session.AllowsConstrainedNetworkAccess = false;
    options.Ios.ConfigureRequest = (message, request) => message["X-App"] = "photos";
#else
    // The handler of the library: change it, put yours around it, or return another one
    options.ConfigureHttpHandler = handler =>
    {
        handler.Proxy = new WebProxy("http://proxy.example.com:8080");
        return new LoggingHandler { InnerHandler = handler };
    };
#endif
})
```

iOS and macOS move the bytes out of your app, so there is no `HttpClient` there: the two hooks change its session and each
request. The cookies of your app are not sent with the transfers, on any platform; to send one, set the `Cookie` header.

## Expired tokens

A transfer may wait hours for the network, and its token expires meanwhile. Implement `ITransferAuthorizer` in the class
of your handler: a 401 asks you the new headers, then the transfer is sent again.

```csharp
public sealed class MyTransferHandler(ISession session) : ITransferHandler, ITransferAuthorizer
{
    public async Task<IReadOnlyDictionary<string, string>?> RenewAuthorizationAsync(
        TransferUnauthorized unauthorized, CancellationToken cancellationToken)
    {
        string? token = await session.GetFreshTokenAsync(cancellationToken);
        return token == null ? null : new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" };
    }

    // OnFinishedAsync...
}
```

- The headers returned replace those with the same name; the others stay.
- `null` gives up: the transfer fails with its 401.
- An exception (e.g. no network) asks again after a pause, without sending the file with the old token.
- A renewal does not count as an attempt, and there are at most 3 for a transfer.
- One transfer at a time asks: when the first renewed the token, give the same to the others.

## Follow the transfers

```csharp
// A collection to bind: each item is a TransferInfo, replaced when it changes
var monitor = new TransferMonitor(manager, page.Dispatcher);
transfersView.ItemsSource = monitor.Transfers;

// Or wait for one
TransferResult result = await manager.WatchAsync("photo-42");
```

| Member of `IBackgroundTransferManager` | Description |
|---|---|
| `EnqueueAsync` | Adds a transfer; its id must be unique among those not forgotten |
| `PauseAsync`, `ResumeAsync` | A download goes on from where it was, an upload starts again (unless it is `Resumable`) |
| `CancelAsync` | Stops it and deletes its partial files |
| `GetAsync`, `GetAllAsync` | The state, progress and last error now |
| `WatchAsync` | Waits for the end of a transfer |
| `ForgetAsync` | Deletes the record and the response kept by the library |
| `TransferUpdated`, `TransferFinished` | Events, on a background thread |

## Errors and retries

```csharp
options.DefaultRetryPolicy = new TransferRetryPolicy
{
    MaxRetryDuration = TimeSpan.FromHours(12),
    MaxAttempts = 20,
};
```

| `TransferRetryPolicy` | Default | Description |
|---|---|---|
| `MaxRetryDuration` | 1 hour | Time from the first attempt after which a failure is final. Stops of the system do not end a transfer; a wait for the network has this time of its own, from its start |
| `MaxAttempts` | 10 | Attempts at most; the waits for the network and the stops of the system do not count |
| `InitialDelay`, `BackoffFactor`, `MaxDelay` | 5 s, 2, 5 min | The pause between two attempts, growing |
| `RetryableStatusCodes` | 408, 429, 502, 503, 504 | The statuses tried again; the others are final |
| `RetryWhenRequestSent` | `false` | Sends again also a request that cannot be repeated whose answer was lost |

A `POST` sent entirely whose answer was lost **is not sent again**: the server may have done the work. It fails with
`Error.RequestFullySent`, and your app can check. If it can be repeated (it only reads, or the server knows a key of
yours) set `Idempotent = true` in the request.

A small `POST` on a connection just lost counts as sent too: the system took its bytes, and nobody can tell whether they
arrived. For the ones that must get there, use a key the server knows and `Idempotent = true`.

An upload of 1 MB or more waits for the server to accept it before sending the file (`Expect: 100-continue`), so an
expired token costs no data. On iOS and Mac Catalyst the system decides.

The body of an error status is on `TransferResult.ResponseFilePath` too. For a download it is a file of its own: the one
you asked for is written only by a success.

## Options

| `BackgroundTransferOptions` | Default | Description |
|---|---|---|
| `MaxConcurrentTransfers` | 2 | Transfers that move bytes at the same time |
| `DefaultRetryPolicy` | see above | For the requests without their own |
| `ConnectTimeout` | 30 s | To open a connection |
| `IdleTimeout` | 60 s | Without moving a byte |
| `ResponseTimeout` | 5 min | For the answer, after the whole request was sent |
| `IosResourceTimeout` | 1 day | The longest time of a transfer on iOS and Mac Catalyst, waits included |
| `ProgressNotification` | title and percent | The notification of the progress on Android |
| `StoreFolder` | private, not in the backups | The folder of the queue |
| `ConfigureHttpHandler` | none | Changes the HTTP client, not on iOS and Mac Catalyst |
| `Android` | | Channels, small icon and id of the notifications |
| `Ios` | | `ConfigureSession` and `ConfigureRequest`, only in code for iOS and Mac Catalyst |

## Security

- The queue is on files private to the app, **not encrypted**: the headers too, with their tokens, until `ForgetAsync`.
  Prefer short-lived tokens, renewed with `ITransferAuthorizer`, and put nothing secret in `Metadata`.
- The queue is excluded from the backups of the system (Android, iOS and Mac): its tokens do not leave the device, and a
  phone restored from a backup does not send old transfers again. With a `StoreFolder` of yours, exclude it yourself.
- A resumable upload sends your headers also to the address the server gives for it, as the other tus clients do. An
  address without `https` is refused when yours has it.
- Redirects are followed. `Authorization` is not sent to the new address, other headers of yours are: use only addresses
  you trust.
- Headers that are not valid (e.g. with a line break) are refused by `EnqueueAsync`.

## Platform notes

**Android**

- The worker goes in the foreground (`dataSync`) only when a transfer can move bytes. Android 15+ allows about 6 hours a
  day of it in the background: past them the transfers go on as a normal job, that the system stops and resumes.
- The engine is `SocketsHttpHandler`, not the native handler: the proxy of the system and the certificates added by the
  user may be treated differently.

**iOS**

- If the **user** closes the app from the app switcher, iOS stops its transfers: they start again when the app is opened.
- iOS decides when to move the bytes, and may repeat by itself a request that timed out. For a `POST` that must not be
  done twice, send a key the server can recognize.
- `MaxConcurrentTransfers` is the number of connections per server: with HTTP/2 more transfers may share one.
- A transfer without a network in the background ends when `IosResourceTimeout` passes.

**Mac Catalyst**

- It works as on iOS, with the same code. The transfers go on also when the user quits the app.
- macOS may not start the app again to deliver the outcomes: they come when the user opens it.

**Windows**: the transfers run in the process, as long as the app is open. There are no notifications yet.

## Showcase app

[`samples/BackgroundTransfer.Showcase`](samples/BackgroundTransfer.Showcase)
works with a small server for your computer: uploads and downloads of 20 MB, a slow download to leave the app while it
runs, a busy server, an expired token, a form, a resumable upload.

```shell
dotnet run --project samples/TransferServer
dotnet build samples/BackgroundTransfer.Showcase -f net11.0-android -t:Run
dotnet build samples/BackgroundTransfer.Showcase -f net11.0-ios -t:Run
dotnet build samples/BackgroundTransfer.Showcase -f net11.0-maccatalyst -t:Run
```

On an iOS simulator the environment variable `TRANSFER_DEMO` starts transfers without a tap: `upload`, `download`,
`slow`, `busy`, `token`, `pause`, `empty`, `form`, `resumable`, `resumable-pause`, `chunks`.

```shell
SIMCTL_CHILD_TRANSFER_DEMO=slow,token xcrun simctl launch booted com.m1ksoftware.transfershowcase
```

## Roadmap

**Before 1.0.0**

- Windows (next preview): a target of its own, with notifications; the transfers run while the app is open
- Long runs on real iPhones, and on Android phones of brands that close the apps in the background
- The public API fixed, after your feedback on the previews
- The package marked for full trimming and Native AOT, and tested with them

**After 1.0.0**

- Transfers started by the user that the system lets run longer: user-initiated jobs on Android 14+, continued
  processing tasks on iOS 26+
- More files in one form

The changes of each version are in the [changelog](CHANGELOG.md). Ideas and bugs:
[open an issue](https://github.com/m1ksoftware/Plugin.Maui.BackgroundTransfer/issues).

## Contributing

Pull requests are welcome. Every public member has XML documentation and the logic has unit tests:
`dotnet test tests/Plugin.Maui.BackgroundTransfer.Tests`.

## Support the project

Background Transfer is completely free. If you are using it, have used it, like it, or simply want to say thanks and
support my work, buy me a coffee! ☕

[![Buy me a coffee](https://img.shields.io/badge/Buy%20me%20a%20coffee-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/m1ksoftware)

A star on GitHub, an issue or a pull request help a lot too. Thank you!

## License

[Apache License 2.0](LICENSE) © 2026 Michele Nucci. See also [NOTICE](NOTICE).
