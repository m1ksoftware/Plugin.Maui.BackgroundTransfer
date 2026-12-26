# Changelog

All notable changes to this project are documented in this file. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.0.0-preview.1] - 2026-12-26

The first public preview of version 1.0. The API may still change before 1.0.0.

### Added

**The queue**

- `IBackgroundTransferManager` (`UseBackgroundTransfer`): a persistent queue of uploads and downloads, at most
  `MaxConcurrentTransfers` at a time; `EnqueueAsync`, `CancelAsync`, `PauseAsync`, `ResumeAsync`, `GetAsync`,
  `GetAllAsync`, `WatchAsync`, `ForgetAsync`; events `TransferUpdated` (throttled) and `TransferFinished`.
- `TransferRequest`: method, headers, content type, body from a file or a small body in memory, response file (also for
  uploads), metered networks, resumed downloads, compressed responses, retries, title, metadata.
- `ITransferHandler`: each outcome delivered once, also when the system starts the app in the background; a delivery that
  fails is tried again, at most 3 times. The notification it returns is shown.
- `TransferMonitor`: the transfers as a bindable collection.
- The queue is kept out of the backups of the system.

**Uploads and downloads**

- Downloads that go on from the bytes they have (`Range` and `If-Range`), only when the file on the server did not change.
- `TransferRequest.Multipart` (`MultipartForm`): an upload sent as a form, with fields.
- `TransferRequest.Resumable` (`ResumableUpload`): an upload that goes on from the bytes the server has, with the tus
  protocol 1.0.0; on iOS and Mac Catalyst every request of the protocol is made by the background session. `TransferResult.UploadUri`.
- `ITransferAuthorizer`: a transfer refused with 401 asks the app new headers and goes on, not counted as an attempt; one
  renewal at a time, at most 3 for a transfer, asked again later when the app cannot renew now.

**Errors and retries**

- Errors by kind, with `RequestFullySent`: a request that cannot be repeated is not sent again when its answer was lost,
  also after a stop of the system. `TransferRequest.Idempotent` tells that a `POST` can be repeated.
- `TransferRetryPolicy`: time window, attempts, growing pause, retried statuses, `RetryWhenRequestSent`.
- Timeouts to connect, without moving a byte, and for the answer.

**Platforms**

- Android: WorkManager, in the foreground (`dataSync`) while it transfers, as a normal job when the system refuses the
  foreground; it starts again after the process dies, when the network is back or a pause is over. Notifications of the
  progress and of the outcomes.
- iOS and Mac Catalyst: one background `NSURLSession`; `BackgroundTransferPlatform.HandleEventsForBackgroundUrl`; local notifications of the
  outcomes. The cookies of the app are not sent, as on Android.
- `BackgroundTransferOptions.ConfigureHttpHandler` (Android and in process), `Ios.ConfigureSession` and
  `Ios.ConfigureRequest`: the app changes the HTTP client and the background session.
- Targets: .NET 10 and .NET 11, Android 7.0 (API 24), iOS 15 and Mac Catalyst 15 (17 with .NET 11) or later.
- Showcase app and sample server.

[Unreleased]: https://github.com/m1ksoftware/Plugin.Maui.BackgroundTransfer/compare/v1.0.0-preview.1...HEAD
[1.0.0-preview.1]: https://github.com/m1ksoftware/Plugin.Maui.BackgroundTransfer/releases/tag/v1.0.0-preview.1
