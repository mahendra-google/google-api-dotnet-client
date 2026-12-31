/*
Copyright 2012 Google Inc

Licensed under the Apache License, Version 2.0 (the "License");
you may not use this file except in compliance with the License.
You may obtain a copy of the License at

    http://www.apache.org/licenses/LICENSE-2.0

Unless required by applicable law or agreed to in writing, software
distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
See the License for the specific language governing permissions and
limitations under the License.
*/

using Google.Apis.Http;
using Google.Apis.Json;
using Google.Apis.Logging;
using Google.Apis.Requests;
using Google.Apis.Responses;
using Google.Apis.Services;
using Google.Apis.Testing;
using Google.Apis.Util;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Google.Apis.Upload
{
    /// <summary>
    /// Media upload which uses Google's resumable media upload protocol to upload data.
    /// </summary>
    /// <remarks>
    /// See: https://developers.google.com/drive/manage-uploads#resumable for more information on the protocol.
    /// </remarks>
    public abstract class ResumableUpload
    {
        #region Constants

        /// <summary>The class logger.</summary>
        private static readonly ILogger Logger = ApplicationContext.Logger.ForType<ResumableUpload>();

        private const int KB = 0x400;
        private const int MB = 0x100000;

        /// <summary>Minimum chunk size (except the last one). Default value is 256*KB.</summary>
        public const int MinimumChunkSize = 256 * KB;

        /// <summary>Default chunk size. Default value is 10*MB.</summary>
        public const int DefaultChunkSize = 10 * MB;

        /// <summary>
        /// Defines how many bytes are read from the input stream in each stream read action. 
        /// The read will continue until we read <see cref="MinimumChunkSize"/> or we reached the end of the stream.
        /// </summary>
        internal int BufferSize = 4 * KB;

        /// <summary>Indicates the stream's size is unknown.</summary>
        private const int UnknownSize = -1;
        /// <summary>Content-Range header value for the body upload of zero length files.</summary>
        private const string ZeroByteContentRangeHeader = "bytes */0";

        /// <summary>
        /// The x-goog-api-client header value used for resumable uploads initiated without any options or an HttpClient.
        /// </summary>
        private static readonly string DefaultGoogleApiClientHeader = new VersionHeaderBuilder().AppendDotNetEnvironment().AppendAssemblyVersion("gdcl", typeof(ResumableUpload)).ToString();
        #endregion // Constants

        #region Construction

        /// <summary>
        /// Creates a <see cref="ResumableUpload"/> instance.
        /// </summary>
        /// <param name="contentStream">The data to be uploaded. Must not be null.</param>
        /// <param name="options">The options for the upload operation. May be null.</param>
        protected ResumableUpload(Stream contentStream, ResumableUploadOptions options)
        {
            contentStream.ThrowIfNull(nameof(contentStream));
            ContentStream = contentStream;
            // Check if the stream length is known.
            StreamLength = ContentStream.CanSeek ? ContentStream.Length : UnknownSize;
            HttpClient = options?.ConfigurableHttpClient ?? new HttpClientFactory().CreateHttpClient(new CreateHttpClientArgs { ApplicationName = "ResumableUpload", GZipEnabled = true, GoogleApiClientHeader = DefaultGoogleApiClientHeader });
            Options = options;
        }

        /// <summary>
        /// Creates a <see cref="ResumableUpload"/> instance for a resumable upload session which has already been initiated.
        /// </summary>
        /// <remarks>
        /// See https://cloud.google.com/storage/docs/json_api/v1/how-tos/resumable-upload#start-resumable for more information about initiating
        /// resumable upload sessions and saving the session URI, or upload URI.
        /// </remarks>
        /// <param name="uploadUri">The session URI of the resumable upload session. Must not be null.</param>
        /// <param name="contentStream">The data to be uploaded. Must not be null.</param>
        /// <param name="options">The options for the upload operation. May be null.</param>
        /// <returns>The instance which can be used to upload the specified content.</returns>
        public static ResumableUpload CreateFromUploadUri(
            Uri uploadUri,
            Stream contentStream,
            ResumableUploadOptions options = null)
        {
            uploadUri.ThrowIfNull(nameof(uploadUri));
            return new InitiatedResumableUpload(uploadUri, contentStream, options);
        }

        private sealed class InitiatedResumableUpload : ResumableUpload
        {
            private Uri _initiatedUploadUri;

            public InitiatedResumableUpload(Uri uploadUri, Stream contentStream, ResumableUploadOptions options)
                : base(contentStream, options)
            {
                _initiatedUploadUri = uploadUri;
                ManualSessionUri = uploadUri;
            }

            public override Task<Uri> InitiateSessionAsync(CancellationToken cancellationToken = default(CancellationToken))
            {
                return Task.FromResult(_initiatedUploadUri);
            }
        }

        #endregion // Construction

        #region Properties


        /// <summary>
        /// Gets the options used to control the resumable upload.
        /// </summary>
        protected ResumableUploadOptions Options { get; }

        /// <summary>
        /// Gets the HTTP client to use to make requests.
        /// </summary>
        internal ConfigurableHttpClient HttpClient { get; }

        /// <summary>Gets or sets the stream to upload.</summary>
        public Stream ContentStream { get; }

        /// <summary>
        /// Gets or sets the length of the steam. Will be <see cref="UnknownSize" /> if the media content length is 
        /// unknown. 
        /// </summary>
        internal long StreamLength { get; set; }

        /// <summary>
        /// The buffer used for reading from the stream, to prepare HTTP requests.
        /// This is used for both seekable and non-seekable streams, but in a slightly different way:
        /// with seekable streams, we never reuse any *data* between chunks, just the allocated byte arrays.
        /// For non-seekable streams, if some of the data we sent was not received by the server,
        /// we reuse the data in the buffer.
        /// </summary>
        private UploadBuffer Buffer { get; set; }

        /// <summary>
        /// Gets or sets the resumable session URI. 
        /// See https://developers.google.com/drive/manage-uploads#save-session-uri" for more details.
        /// </summary>
        private Uri UploadUri { get; set; }

        /// <summary>Gets or sets the amount of bytes the server had received so far.</summary>
        private long BytesServerReceived { get; set; }

        /// <summary>Gets or sets the amount of bytes the client had sent so far.</summary>
        private long BytesClientSent { get; set; }

        /// <summary>Change this value ONLY for testing purposes!</summary>
        [VisibleForTestOnly]
        protected int chunkSize = DefaultChunkSize;

        /// <summary>
        /// Gets or sets the size of each chunk sent to the server.
        /// Chunks (except the last chunk) must be a multiple of <see cref="MinimumChunkSize"/> to be compatible with 
        /// Google upload servers.
        /// </summary>
        public int ChunkSize
        {
            get { return chunkSize; }
            set
            {
                if (value < MinimumChunkSize)
                {
                    throw new ArgumentOutOfRangeException("ChunkSize");
                }
                chunkSize = value;
            }
        }

        #endregion // Properties

        #region Events

        /// <summary>Event called whenever the progress of the upload changes.</summary>
        public event Action<IUploadProgress> ProgressChanged;

        /// <summary>
        /// Interceptor used to propagate data successfully uploaded on each chunk.
        /// </summary>
        public StreamInterceptor UploadStreamInterceptor { get; set; }

        /// <summary>
        /// Event called when the final chunk of the data is uploading.
        /// This event may be called multiple times if the final chunk upload is retried.
        /// Any handler attached to this event should be idempotent.
        /// </summary>
        public event Action<HttpRequestMessage> LastRequestExecuting;

        #endregion //Events

        #region Error handling (Exception and 5xx)

        /// <summary>
        /// Callback class that is invoked on abnormal response or an exception.
        /// This class changes the request to query the current status of the upload in order to find how many bytes  
        /// were successfully uploaded before the error occurred.
        /// See https://developers.google.com/drive/manage-uploads#resume-upload for more details.
        /// </summary>
        class ServerErrorCallback : IHttpUnsuccessfulResponseHandler, IHttpExceptionHandler
        {
            private ResumableUpload Owner { get; set; }

            /// <summary>
            /// Constructs a new callback and register it as unsuccessful response handler and exception handler on the 
            /// configurable message handler.
            /// </summary>
            public ServerErrorCallback(ResumableUpload resumable)
            {
                this.Owner = resumable;
            }

            public void AddToRequest(HttpRequestMessage request)
            {
                request.SetOption(ConfigurableMessageHandler.ExceptionHandlerKey,new List<IHttpExceptionHandler> { this });
                request.SetOption(ConfigurableMessageHandler.UnsuccessfulResponseHandlerKey, new List<IHttpUnsuccessfulResponseHandler> { this });
            }

            public Task<bool> HandleResponseAsync(HandleUnsuccessfulResponseArgs args)
            {
                var result = false;
                var statusCode = (int)args.Response.StatusCode;
                // Handle the error if and only if all the following conditions occur:
                // - there is going to be an actual retry
                // - the message request is for media upload with the current Uri (remember that the message handler
                //   can be invoked from other threads \ messages, so we should call server error callback only if the
                //   request is in the current context).
                // - we got a 5xx server error.
                if (args.SupportsRetry && args.Request.RequestUri.Equals(Owner.UploadUri) && statusCode / 100 == 5)
                {
                    result = OnServerError(args.Request);
                }

                TaskCompletionSource<bool> tcs = new TaskCompletionSource<bool>();
                tcs.SetResult(result);
                return tcs.Task;
            }

            public Task<bool> HandleExceptionAsync(HandleExceptionArgs args)
            {
                var result = args.SupportsRetry && !args.CancellationToken.IsCancellationRequested &&
                    args.Request.RequestUri.Equals(Owner.UploadUri) ? OnServerError(args.Request) : false;

                TaskCompletionSource<bool> tcs = new TaskCompletionSource<bool>();
                tcs.SetResult(result);
                return tcs.Task;
            }

            /// <summary>Changes the request in order to resume the interrupted upload.</summary>
            private bool OnServerError(HttpRequestMessage request)
            {
                // Clear all headers and set Content-Range and Content-Length headers.
                var range = String.Format("bytes */{0}", Owner.StreamLength < 0 ? "*" : Owner.StreamLength.ToString());
                request.Headers.Clear();
                request.Method = System.Net.Http.HttpMethod.Put;
                request.SetEmptyContent().Headers.Add("Content-Range", range);
                return true;
            }
        }

        #endregion

        #region Progress Monitoring

        /// <summary>Class that communicates the progress of resumable uploads to a container.</summary>
        internal class ResumableUploadProgress : IUploadProgress
        {
            /// <summary>
            /// Create a ResumableUploadProgress instance.
            /// </summary>
            /// <param name="status">The status of the upload.</param>
            /// <param name="bytesSent">The number of bytes sent so far.</param>
            public ResumableUploadProgress(UploadStatus status, long bytesSent)
            {
                Status = status;
                BytesSent = bytesSent;
            }

            /// <summary>
            /// Create a ResumableUploadProgress instance.
            /// </summary>
            /// <param name="exception">An exception that occurred during the upload.</param>
            /// <param name="bytesSent">The number of bytes sent before this exception occurred.</param>
            public ResumableUploadProgress(Exception exception, long bytesSent)
            {
                Status = UploadStatus.Failed;
                BytesSent = bytesSent;
                Exception = exception;
                ExceptionDispatchInfo = ExceptionDispatchInfo.Capture(exception);
            }

            public UploadStatus Status { get; }
            public long BytesSent { get; }
            public Exception Exception { get; }

            /// <summary>
            /// The original dispatch information for <see cref="Exception"/>. This is null
            /// if and only if <see cref="Exception"/> is null.
            /// </summary>
            public ExceptionDispatchInfo ExceptionDispatchInfo { get; }
        }

        /// <summary>
        /// Current state of progress of the upload.
        /// </summary>
        /// <seealso cref="ProgressChanged"/>
        private ResumableUploadProgress Progress { get; set; }

        /// <summary>
        /// Updates the current progress and call the <see cref="ProgressChanged"/> event to notify listeners.
        /// </summary>
        private void UpdateProgress(ResumableUploadProgress progress)
        {
            Progress = progress;
            ProgressChanged?.Invoke(progress);
        }

        /// <summary>
        /// Get the current progress state.
        /// </summary>
        /// <returns>An IUploadProgress describing the current progress of the upload.</returns>
        /// <seealso cref="ProgressChanged"/>
        public IUploadProgress GetProgress()
        {
            return Progress;
        }

        #endregion

        #region UploadSessionData
        /// <summary>
        /// Event called when an UploadUri is created. 
        /// Not needed if the application program will not support resuming after a program restart.
        /// </summary>
        /// <remarks>
        /// Within the event, persist the UploadUri to storage.
        /// It is strongly recommended that the full path filename (or other media identifier) is also stored so that it can be compared to the current open filename (media) upon restart.
        /// </remarks>
        public event Action<IUploadSessionData> UploadSessionData;
        /// <summary>
        /// Data to be passed to the application program to allow resuming an upload after a program restart.
        /// </summary>
        private class ResumeableUploadSessionData : IUploadSessionData
        {
            /// <summary>
            /// Create a ResumeableUploadSessionData instance to pass the UploadUri to the client.
            /// </summary>
            /// <param name="uploadUri">The resumable session URI.</param>
            public ResumeableUploadSessionData(Uri uploadUri)
            {
                UploadUri = uploadUri;
            }
            public Uri UploadUri { get; private set; }
        }
        /// <summary>
        /// Send data (UploadUri) to application so it can store it to persistent storage.
        /// </summary>
        private void SendUploadSessionData(ResumeableUploadSessionData sessionData)
        {
            UploadSessionData?.Invoke(sessionData);
        }
        #endregion

        #region Upload Implementation

        /// <summary>
        /// Uploads the content to the server. This method is synchronous and will block until the upload is completed.
        /// </summary>
        /// <remarks>
        /// In case the upload fails the <see cref="IUploadProgress.Exception"/> will contain the exception that
        /// cause the failure.
        /// </remarks>
        public IUploadProgress Upload()
        {
            return UploadAsync(CancellationToken.None).Result;
        }

        /// <summary>Uploads the content asynchronously to the server.</summary>
        public Task<IUploadProgress> UploadAsync()
        {
            return UploadAsync(CancellationToken.None);
        }

        /// <summary>Uploads the content to the server using the given cancellation token.</summary>
        /// <remarks>
        /// In case the upload fails <see cref="IUploadProgress.Exception"/> will contain the exception that
        /// cause the failure. The only exception which will be thrown is 
        /// <see cref="System.Threading.Tasks.TaskCanceledException"/> which indicates that the task was canceled.
        /// </remarks>
        /// <param name="cancellationToken">A cancellation token to cancel operation.</param>
        public async Task<IUploadProgress> UploadAsync(CancellationToken cancellationToken)
        {
            BytesServerReceived = 0;
            UpdateProgress(new ResumableUploadProgress(UploadStatus.Starting, 0));

            try
            {
                UploadUri = await InitiateSessionAsync(cancellationToken).ConfigureAwait(false);
                if (ContentStream.CanSeek)
                {
                    SendUploadSessionData(new ResumeableUploadSessionData(UploadUri));
                }
                Logger.Debug("MediaUpload[{0}] - Start uploading...", UploadUri);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "MediaUpload - Exception occurred while initializing the upload");
                UpdateProgress(new ResumableUploadProgress(ex, BytesServerReceived));
                return Progress;
            }

            return await UploadCoreAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Resumes the upload from the last point it was interrupted. 
        /// Use when resuming and the program was not restarted.
        /// </summary>
        public IUploadProgress Resume()
        {
            return ResumeAsync(null, CancellationToken.None).Result;
        }
        /// <summary>
        /// Resumes the upload from the last point it was interrupted. 
        /// Use when the program was restarted and you wish to resume the upload that was in progress when the program was halted. 
        /// Implemented only for ContentStreams where .CanSeek is True.
        /// </summary>
        /// <remarks>
        /// In your application's UploadSessionData Event Handler, store UploadUri.AbsoluteUri property value (resumable session URI string value)
        /// to persistent storage for use with Resume() or ResumeAsync() upon a program restart.
        /// It is strongly recommended that the FullPathFilename of the media file that is being uploaded is saved also so that a subsequent execution of the
        /// program can compare the saved FullPathFilename value to the FullPathFilename of the media file that it has opened for uploading.
        /// You do not need to seek to restart point in the ContentStream file.
        /// </remarks>
        /// <param name="uploadUri">VideosResource.InsertMediaUpload UploadUri property value that was saved to persistent storage during a prior execution.</param>
        public IUploadProgress Resume(Uri uploadUri)
        {
            return ResumeAsync(uploadUri, CancellationToken.None).Result;
        }
        /// <summary>
        /// Asynchronously resumes the upload from the last point it was interrupted.
        /// </summary>
        /// <remarks>
        /// You do not need to seek to restart point in the ContentStream file.
        /// </remarks>
        public Task<IUploadProgress> ResumeAsync()
        {
            return ResumeAsync(null, CancellationToken.None);
        }
        /// <summary>
        /// Asynchronously resumes the upload from the last point it was interrupted. 
        /// Use when resuming and the program was not restarted.
        /// </summary>
        /// <remarks>
        /// You do not need to seek to restart point in the ContentStream file.
        /// </remarks>
        /// <param name="cancellationToken">A cancellation token to cancel the asynchronous operation.</param>
        public Task<IUploadProgress> ResumeAsync(CancellationToken cancellationToken)
        {
            return ResumeAsync(null, cancellationToken);
        }
        /// <summary>
        /// Asynchronously resumes the upload from the last point it was interrupted. 
        /// Use when resuming and the program was restarted.
        /// Implemented only for ContentStreams where .CanSeek is True.
        /// </summary>
        /// <remarks>
        /// In your application's UploadSessionData Event Handler, store UploadUri.AbsoluteUri property value (resumable session URI string value)
        /// to persistent storage for use with Resume() or ResumeAsync() upon a program restart.
        /// It is strongly recommended that the FullPathFilename of the media file that is being uploaded is saved also so that a subsequent execution of the
        /// program can compare the saved FullPathFilename value to the FullPathFilename of the media file that it has opened for uploading.
        /// You do not need to seek to restart point in the ContentStream file.
        /// </remarks>
        /// <param name="uploadUri">VideosResource.InsertMediaUpload UploadUri property value that was saved to persistent storage during a prior execution.</param>
        public Task<IUploadProgress> ResumeAsync(Uri uploadUri)
        {
            return ResumeAsync(uploadUri, CancellationToken.None);
        }
        /// <summary>
        /// Asynchronously resumes the upload from the last point it was interrupted. 
        /// Use when the program was restarted and you wish to resume the upload that was in progress when the program was halted.
        /// Implemented only for ContentStreams where .CanSeek is True.
        /// </summary>
        /// <remarks>
        /// In your application's UploadSessionData Event Handler, store UploadUri.AbsoluteUri property value (resumable session URI string value)
        /// to persistent storage for use with Resume() or ResumeAsync() upon a program restart.
        /// It is strongly recommended that the FullPathFilename of the media file that is being uploaded is saved also so that a subsequent execution of the
        /// program can compare the saved FullPathFilename value to the FullPathFilename of the media file that it has opened for uploading.
        /// You do not need to seek to restart point in the ContentStream file.
        /// </remarks>
        /// <param name="uploadUri">VideosResource.InsertMediaUpload UploadUri property value that was saved to persistent storage during a prior execution.</param>
        /// <param name="cancellationToken">A cancellation token to cancel the asynchronous operation.</param>
        public async Task<IUploadProgress> ResumeAsync(Uri uploadUri, CancellationToken cancellationToken)
        {
            // When called with uploadUri parameter of non-null value, the UploadUri is being
            // provided upon a program restart to resume a previously interrupted upload.
            if (uploadUri != null)
            {
                if (ContentStream.CanSeek)
                {
                    Logger.Info("Resuming after program restart: UploadUri={0}", uploadUri);
                    UploadUri = uploadUri;
                }
                else
                {
                    throw new NotImplementedException("Resume after program restart not allowed when ContentStream.CanSeek is false");
                }
            }
            if (UploadUri == null)
            {
                Logger.Info("There isn't any upload in progress, so starting to upload again");
                return await UploadAsync(cancellationToken).ConfigureAwait(false);
            }
            // The first "resuming" request is to query the server in which point the upload was interrupted.
            var range = String.Format("bytes */{0}", StreamLength < 0 ? "*" : StreamLength.ToString());
            HttpRequestMessage request = new RequestBuilder()
            {
                BaseUri = UploadUri,
                Method = HttpConsts.Put
            }.CreateRequest();
            request.SetEmptyContent().Headers.Add("Content-Range", range);

            try
            {
                HttpResponseMessage response;
                new ServerErrorCallback(this).AddToRequest(request);
                response = await HttpClient.SendAsync(request, cancellationToken)
                    .ConfigureAwait(false);

                if (await HandleResponse(response).ConfigureAwait(false))
                {
                    // All the media was successfully upload.
                    UpdateProgress(new ResumableUploadProgress(UploadStatus.Completed, BytesServerReceived));
                    return Progress;
                }
            }
            catch (TaskCanceledException ex)
            {
                Logger.Error(ex, "MediaUpload[{0}] - Task was canceled", UploadUri);
                UpdateProgress(new ResumableUploadProgress(ex, BytesServerReceived));
                throw;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "MediaUpload[{0}] - Exception occurred while resuming uploading media", UploadUri);
                UpdateProgress(new ResumableUploadProgress(ex, BytesServerReceived));
                return Progress;
            }

            // Continue to upload the media stream.
            return await UploadCoreAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>The core logic for uploading a stream. It is used by the upload and resume methods.</summary>
        private async Task<IUploadProgress> UploadCoreAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!await SendNextChunkAsync(ContentStream, cancellationToken).ConfigureAwait(false))
                {
                    UpdateProgress(new ResumableUploadProgress(UploadStatus.Uploading, BytesServerReceived));
                }
                UpdateProgress(new ResumableUploadProgress(UploadStatus.Completed, BytesServerReceived));
            }
            catch (TaskCanceledException ex)
            {
                Logger.Error(ex, "MediaUpload[{0}] - Task was canceled", UploadUri);
                UpdateProgress(new ResumableUploadProgress(ex, BytesServerReceived));
                throw;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "MediaUpload[{0}] - Exception occurred while uploading media", UploadUri);
                UpdateProgress(new ResumableUploadProgress(ex, BytesServerReceived));
            }

            return Progress;
        }

        /// <summary>
        /// Initiates the resumable upload session and returns the session URI, or upload URI.
        /// See https://developers.google.com/drive/manage-uploads#start-resumable and
        /// https://cloud.google.com/storage/docs/json_api/v1/how-tos/resumable-upload#start-resumable for more information.
        /// </summary>
        /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
        /// <returns>
        /// The task containing the session URI to use for the resumable upload.
        /// </returns>
        public abstract Task<Uri> InitiateSessionAsync(CancellationToken cancellationToken = default(CancellationToken));

        /// <summary>
        /// Process a response from the final upload chunk call.
        /// </summary>
        /// <param name="httpResponse">The response body from the final uploaded chunk.</param>
        protected virtual void ProcessResponse(HttpResponseMessage httpResponse)
        {
        }

        /// <summary>Uploads the next chunk of data to the server.</summary>
        /// <returns><c>True</c> if the entire media has been completely uploaded.</returns>
        protected async Task<bool> SendNextChunkAsync(Stream stream, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            HttpRequestMessage request = new RequestBuilder()
                {
                    BaseUri = UploadUri,
                    Method = HttpConsts.Put
                }.CreateRequest();
            new ServerErrorCallback(this).AddToRequest(request);

            // Prepare next chunk to send, populating the Buffer property. (This may reuse an existing
            // buffer, or create a new one.)
            var preparationTask = ContentStream.CanSeek
                ? PrepareBufferKnownSizeAsync(stream, cancellationToken)
                : PrepareBufferUnknownSizeAsync(stream, cancellationToken);
            await preparationTask.ConfigureAwait(false);
            var content = Buffer.CreateContent(out var contentLength);
            content.Headers.Add("Content-Range", GetContentRangeHeader(BytesServerReceived, contentLength));
            request.Content = content;

            BytesClientSent = BytesServerReceived + contentLength;
            if (StreamLength != UnknownSize && BytesClientSent == StreamLength)
            {
                LastRequestExecuting?.Invoke(request);
            }
            Logger.Debug("MediaUpload[{0}] - Sending bytes={1}-{2}", UploadUri, BytesServerReceived,
                BytesClientSent - 1);

            // We can't assume that the server actually received all the data. It almost always does,
            // but just occasionally it'll return a 308 that makes us resend a chunk. We need to
            // be aware of that so that the upload interceptor is called appropriately afterwards.
            long bytesServerReceivedBefore = BytesServerReceived;
            HttpResponseMessage response = await HttpClient.SendAsync(request, cancellationToken)
                .ConfigureAwait(false);
            var completed = await HandleResponse(response).ConfigureAwait(false);
            long bytesServerReceivedAfter = BytesServerReceived;

            int bytesReceivedFromChunk = (int) (bytesServerReceivedAfter - bytesServerReceivedBefore);

            // If we've got an interceptor (e.g. for hashing), we can use it now for as much
            // data as the server actually received.
            Buffer.ExecuteInterceptor(UploadStreamInterceptor, bytesReceivedFromChunk);

            if (completed)
            {
                Buffer = null;
            }
            return completed;
        }

        /// <summary>Handles a media upload HTTP response.</summary>
        /// <returns><c>True</c> if the entire media has been completely uploaded.</returns>
        private async Task<bool> HandleResponse(HttpResponseMessage response)
        {
            if (response.IsSuccessStatusCode)
            {
                MediaCompleted(response);
                return true;
            }
            else if (response.StatusCode == (HttpStatusCode)308)
            {
                // The upload protocol uses 308 to indicate that there is more data expected from the server.
                // If the server has received no bytes, it indicates this by not including
                // a Range header in the response..
                var range = response.Headers.FirstOrDefault(x => x.Key.Equals("range", StringComparison.OrdinalIgnoreCase)).Value?.First();
                BytesServerReceived = GetNextByte(range);
                Logger.Debug("MediaUpload[{0}] - {1} Bytes were sent successfully", UploadUri, BytesServerReceived);
                return false;
            }
            throw await ExceptionForResponseAsync(response).ConfigureAwait(false);
        }

        /// <summary>
        /// Creates a <see cref="GoogleApiException"/> instance using the error response from the server.
        /// </summary>
        /// <param name="response">The error response.</param>
        /// <returns>An exception which can be thrown by the caller.</returns>
        protected async Task<GoogleApiException> ExceptionForResponseAsync(HttpResponseMessage response)
        {
            string effectiveServiceName = Options?.ServiceName ?? "";
            RequestError error = await response
                .DeserializeErrorAsync(effectiveServiceName, Options?.Serializer ?? NewtonsoftJsonSerializer.Instance)
                .ConfigureAwait(false);
            return new GoogleApiException(effectiveServiceName)
            {
                Error = error,
                HttpStatusCode = response.StatusCode
            };
        }

        /// <summary>A callback when the media was uploaded successfully.</summary>
        private void MediaCompleted(HttpResponseMessage response)
        {
            Logger.Debug("MediaUpload[{0}] - media was uploaded successfully", UploadUri?.ToString() ?? RedactedSessionUri);
            ProcessResponse(response);
            BytesServerReceived = StreamLength;
        }

        /// <summary>Prepares the given request with the next chunk in case the steam length is unknown.</summary>
        private async Task PrepareBufferUnknownSizeAsync(Stream stream, CancellationToken cancellationToken)
        {
            // On the first iteration, create a new buffer. On later iterations, reuse any data that hasn't
            // been successfully received yet.
            if (Buffer is null)
            {
                // Initialise state
                // ChunkSize + 1 to give room for one extra byte for end-of-stream checking
                Buffer = new UploadBuffer(this, ChunkSize + 1);
            }
            else
            {
                Buffer.MoveUnsentDataToStartOfBuffer(BytesClientSent, BytesServerReceived);
            }
            // Read any more required bytes from stream, to form the next chunk.
            // We don't rely on reading StreamLength to determine whether we've finished reading or not, as
            // there are corner cases where it can be not unknown, even though we're in the "unknown size" case -
            // see https://github.com/googleapis/google-api-dotnet-client/issues/1449.
            bool finished = await Buffer.PopulateFromStreamAsync(stream, cancellationToken).ConfigureAwait(false);
            if (finished)
            {
                StreamLength = BytesServerReceived + Buffer.Length;
            }
        }

        /// <summary>Prepares the given request with the next chunk in case the steam length is known.</summary>
        private async Task PrepareBufferKnownSizeAsync(Stream stream, CancellationToken cancellationToken)
        {
            // On the first iteration, create a new buffer. On later iterations, just reset it so we can reuse the
            // blocks inside. On the last iteration this may be larger than we need it to be, but that's okay -
            // we just won't use it all.
            if (Buffer is null)
            {
                Buffer = new UploadBuffer(this, ChunkSize);
            }
            else
            {
                Buffer.Reset();
            }

            // Stream length is known and it supports seek and position operations.
            // We can change the stream position and read bytes from the last point.
            // If the number of bytes received by the server isn't equal to the amount of bytes the client sent, we 
            // need to change the position of the input stream, otherwise we can continue from the current position.
            if (stream.Position != BytesServerReceived)
            {
                stream.Position = BytesServerReceived;
            }

            await Buffer.PopulateFromStreamAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Returns the next byte index need to be sent.</summary>
        private long GetNextByte(string range)
        {
            return range == null ? 0 : long.Parse(range.Substring(range.IndexOf('-') + 1)) + 1;
        }

        /// <summary>
        /// Build a content range header of the form: "bytes X-Y/T" where:
        /// <list type="">
        /// <item>X is the first byte being sent.</item>
        /// <item>Y is the last byte in the range being sent (inclusive).</item>
        /// <item>T is the total number of bytes in the range or * for unknown size.</item>
        /// </list>
        /// </summary>
        /// <remarks>
        /// See: RFC2616 HTTP/1.1, Section 14.16 Header Field Definitions, Content-Range
        /// http://www.w3.org/Protocols/rfc2616/rfc2616-sec14.html#sec14.16
        /// </remarks>
        /// <param name="chunkStart">Start of the chunk.</param>
        /// <param name="chunkSize">Size of the chunk being sent.</param>
        /// <returns>The content range header value.</returns>
        private string GetContentRangeHeader(long chunkStart, long chunkSize)
        {
            string strLength = StreamLength < 0 ? "*" : StreamLength.ToString();

            // If a file of length 0 is sent, one chunk needs to be sent with 0 size.
            // This chunk cannot be specified with the standard (inclusive) range header.
            // In this case, use * to indicate no bytes sent in the Content-Range header.
            if (chunkStart == 0 && chunkSize == 0 && StreamLength == 0)
            {
                return ZeroByteContentRangeHeader;
            }
            else
            {
                long chunkEnd = chunkStart + chunkSize - 1;
                return String.Format("bytes {0}-{1}/{2}", chunkStart, chunkEnd, strLength);
            }
        }

        /// <summary>
        /// A buffer to be uploaded. This abstraction allows us to use small byte arrays,
        /// avoiding anything which might end up on the large object heap.
        /// </summary>
        private class UploadBuffer
        {
            private const int BlockSize = 64 * KB;

            /// <summary>
            /// The upload using this buffer; used to find the chunk size etc.
            /// </summary>
            private readonly ResumableUpload upload;
            
            /// <summary>
            /// The capacity of this buffer; <see cref="PopulateFromStreamAsync(Stream, CancellationToken)"/>
            /// will read until the buffer contains this much data.
            /// </summary>
            public int Capacity { get; }

            /// <summary>
            /// The amount of usable data within the buffer.
            /// </summary>
            public int Length { get; private set; }

            /// <summary>
            /// The data in the buffer, divided into blocks each of size (at most) <see cref="BlockSize"/>.
            /// </summary>
            private readonly byte[][] blocks;

            public UploadBuffer(ResumableUpload upload, int capacity)
            {
                this.upload = upload;
                Capacity = capacity;
                int blockCount = (capacity + BlockSize - 1) / BlockSize; // Effectively "round up".
                blocks = new byte[blockCount][];
            }

            /// <summary>
            /// Reads from the stream until the stream has run out of data, or the buffer is full.
            /// </summary>
            /// <param name="stream">The stream to read from</param>
            /// <param name="cancellationToken"></param>
            /// <returns>true if the stream is exhausted; false otherwise</returns>
            public async Task<bool> PopulateFromStreamAsync(Stream stream, CancellationToken cancellationToken)
            {
                int bytesLeft = Capacity - Length;
                while (bytesLeft > 0)
                {
                    byte[] block = EnsureBlockAtPosition(Length, out int blockOffset);
                    // Note that ResumableUpload.BufferSize is badly named at this point. See the docs for its real meaning.
                    int readSize = Math.Min(block.Length - blockOffset, upload.BufferSize);
                    int bytesRead = await stream.ReadAsync(block, blockOffset, readSize, cancellationToken).ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        return true;
                    }
                    Length += bytesRead;
                    bytesLeft -= bytesRead;
                }
                return false;
            }

            /// <summary>
            /// Resets the length of this buffer to 0, *effectively* discarding the data within it.
            /// (The blocks are actually retained for reuse.)
            /// </summary>
            public void Reset() => Length = 0;

            /// <summary>
            /// Returns the block that contains the specified offset, creating it if necessary.
            /// </summary>
            /// <param name="bufferOffset">The offset within the buffer to fetch the block for.</param>
            /// <param name="blockOffset">The offset within the returned block corresponding to <paramref name="bufferOffset"/> within the buffer.</param>
            /// <returns>The block for the given position.</returns>
            private byte[] EnsureBlockAtPosition(int bufferOffset, out int blockOffset)
            {
                int blockIndex = bufferOffset / BlockSize;
                blockOffset = bufferOffset % BlockSize;
                byte[] block = blocks[blockIndex];
                if (block is null)
                {
                    int blockSize = Math.Min(BlockSize, Capacity - blockIndex * BlockSize);
                    block = new byte[blockSize];
                    blocks[blockIndex] = block;
                }
                return block;
            }

            /// <summary>
            /// Moves any unsent data to the start of this buffer, based on the number of bytes we actually sent,
            /// and the number of bytes the server received.
            /// </summary>
            internal void MoveUnsentDataToStartOfBuffer(long bytesClientSent, long bytesServerReceived)
            {
                // "Unsent" data is either data we didn't even try to send (because it's the last byte in the buffer)
                // or data we sent, but the server didn't receive.
                // Or to put it another way: once we work out how many bytes were successfully sent and received,
                // everything else counts as unsent.
                int unreceivedBytes = (int) (bytesClientSent - bytesServerReceived);
                int lastChunkSize = GetActualUploadChunkSize();
                int successBytes = lastChunkSize - unreceivedBytes;
                int unsentBytes = Length - successBytes;

                if (unsentBytes != Length)
                {
                    int srcOffset = Length - unsentBytes;
                    int destOffset = 0;
                    int bytesLeft = unsentBytes;

                    // The way we copy data looks a little odd, but it's basically "copy as much as we can on each iteration"
                    // where we get limited by the blocks we're copying from and to.
                    while (bytesLeft > 0)
                    {
                        var srcBlock = EnsureBlockAtPosition(srcOffset, out int srcBlockOffset);
                        var destBlock = EnsureBlockAtPosition(destOffset, out int destBlockOffset);

                        // Three limits to how much to copy in each iteration:
                        // - The number of bytes we have left to copy
                        // - How much data there is in the source block
                        // - How much space there is in the destination block
                        var bytesToCopy = Math.Min(bytesLeft, Math.Min(srcBlock.Length - srcBlockOffset, destBlock.Length - destBlockOffset));
                        System.Buffer.BlockCopy(srcBlock, srcBlockOffset, destBlock, 0, bytesToCopy);
                        bytesLeft -= bytesToCopy;
                        srcOffset += bytesToCopy;
                        destOffset += bytesToCopy;
                    }

                    Length = unsentBytes;
                }
            }

            /// <summary>
            /// Creates an HttpContent for the data in this buffer, up to <paramref name="contentLength"/> bytes.
            /// </summary>
            /// <param name="contentLength">The length of the content.</param>
            internal HttpContent CreateContent(out int contentLength)
            {
                contentLength = GetActualUploadChunkSize();
                // Using the block size as the buffer size for copying should mean we copy a whole block at a time.
                return new StreamContent(new BufferViewStream(this, contentLength), BlockSize);
            }

            internal void ExecuteInterceptor(StreamInterceptor interceptor, int bytesReceivedFromChunk)
            {
                if (interceptor is null)
                {
                    return;
                }
                // Note: we assume the blocks have genuinely been populated.
                for (int offset = 0; offset < bytesReceivedFromChunk; offset += BlockSize)
                {
                    byte[] block = blocks[offset / BlockSize];
                    interceptor.Invoke(block, 0, Math.Min(BlockSize, bytesReceivedFromChunk - offset));
                }
            }

            /// <summary>
            /// Determines how much data should actually be sent from this buffer.
            /// </summary>
            private int GetActualUploadChunkSize() => Math.Min(upload.ChunkSize, Length);

            /// <summary>
            /// A read-only stream reading from an UploadBuffer, reading all the blocks in turn.
            /// </summary>
            private class BufferViewStream : Stream
            {
                private readonly UploadBuffer _buffer;
                private readonly int _length;
                private int _position;

                internal BufferViewStream(UploadBuffer buffer, int length)
                {
                    _buffer = buffer;
                    _length = length;
                }

                public override bool CanRead => true;
                public override bool CanSeek => true;
                public override bool CanTimeout => false;
                public override bool CanWrite => false;
                public override long Length => _length;
                public override long Position
                {
                    get => _position;
                    set => _position = value >= 0 && value <= int.MaxValue ? (int) value : throw new ArgumentOutOfRangeException();
                }
                public override long Seek(long offset, SeekOrigin origin)
                {
                    switch (origin)
                    {
                        case SeekOrigin.Begin: return Position = offset;
                        case SeekOrigin.Current: return Position += offset;
                        case SeekOrigin.End: return Position = Length + offset;
                        default: throw new ArgumentOutOfRangeException(nameof(origin));
                    }
                }

                public override int Read(byte[] buffer, int offset, int count)
                {
                    if (_position >= _length)
                    {
                        return 0;
                    }
                    // Note: we don't validate buffer, offset and count here - we only use this stream in StreamContent,
                    // which can be trusted to be sensible.

                    var block = _buffer.EnsureBlockAtPosition(_position, out var blockOffset);

                    // First limit the count parameter by how much data we've been asked to return in total.
                    var effectiveCount = Math.Min(count, _length - _position);
                    // Now avoid reading past the end of the block.
                    var bytesToCopy = Math.Min(effectiveCount, block.Length - blockOffset);
                    System.Buffer.BlockCopy(block, blockOffset, buffer, offset, bytesToCopy);
                    _position += bytesToCopy;
                    return bytesToCopy;
                }

                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Flush() => throw new NotSupportedException();
                public override Task FlushAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
                public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new NotSupportedException();
                public override int WriteTimeout
                {
                    get => throw new NotSupportedException();
                    set => throw new NotSupportedException();
                }
            }
        }

        #endregion Upload Implementation

        #region Manual Chunk Upload Implementation

        /// <summary>
        /// The session URI used by the manual chunk operations when no regular upload is in progress. It is set by
        /// <see cref="CreateFromUploadUri"/> and by <see cref="ResumableUpload{TRequest}.InitiateSessionAsync"/>, and is
        /// kept separate from <see cref="UploadUri"/> so that <see cref="UploadAsync(CancellationToken)"/> and
        /// <see cref="ResumeAsync(CancellationToken)"/> behave exactly as before.
        /// </summary>
        internal Uri ManualSessionUri { get; set; }

        /// <summary>
        /// The session URI for the manual chunk operations. Manual operations never use <see cref="UploadUri"/>: an
        /// instance used by <see cref="UploadAsync(CancellationToken)"/> or <see cref="ResumeAsync(CancellationToken)"/>
        /// cannot also be used for manual operations (see <see cref="GetManualSessionUriOrThrow"/>).
        /// </summary>
        private Uri ManualUploadUri => ManualSessionUri;

        /// <summary>
        /// The session URI for logging, without its query string. The full session URI (including the <c>upload_id</c>)
        /// grants upload access to the session, so it must not be written to logs.
        /// </summary>
        private string RedactedSessionUri
        {
            get
            {
                // Must never throw: this is evaluated in log calls, including inside catch blocks.
                Uri uri = ManualUploadUri;
                if (uri is null)
                {
                    return "(no session)";
                }
                if (uri.IsAbsoluteUri)
                {
                    return uri.GetLeftPart(UriPartial.Path);
                }
                // GetLeftPart is not supported for relative URIs; strip the query and fragment by hand.
                string text = uri.OriginalString;
                int end = text.IndexOfAny(new[] { '?', '#' });
                return end < 0 ? text : text.Substring(0, end);
            }
        }

        /// <summary>
        /// Returns the session URI for a manual chunk operation, or throws if there is no usable session. Nothing has
        /// been sent when this throws.
        /// </summary>
        private Uri GetManualSessionUriOrThrow()
        {
            if (UploadUri != null)
            {
                // UploadAsync/ResumeAsync keep their own offset, stream length and progress on this instance; manual
                // operations would overwrite that state (and vice versa).
                throw new InvalidOperationException(
                    "This instance has been used with UploadAsync or ResumeAsync. Use a separate instance (for example from " +
                    "CreateFromUploadUri) for UploadChunkAsync, FinalizeUploadAsync and QueryUploadStatusAsync.");
            }
            Uri uri = ManualUploadUri ?? throw new InvalidOperationException(
                "Upload session has not been initiated. Call InitiateSessionAsync first or create via CreateFromUploadUri.");
            if (!uri.IsAbsoluteUri)
            {
                // Don't include the URI itself: its query string contains the upload_id, which grants upload access.
                throw new InvalidOperationException(
                    $"The upload session URI must be an absolute URI (for example https://storage.googleapis.com/upload/...); got the relative URI '{RedactedSessionUri}'.");
            }
            return uri;
        }

        /// <summary>
        /// Reads the object size reported in a successful (2xx) completion response, if present. Returns <c>null</c> if the body is empty, is not JSON, or has no size.
        /// </summary>
        private static async Task<long?> TryReadCompletedSizeAsync(HttpResponseMessage response)
        {
            if (response.Content is null)
            {
                return null;
            }
            try
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(body))
                {
                    return null;
                }
                var sizeToken = Newtonsoft.Json.Linq.JObject.Parse(body)["size"];
                return sizeToken is not null &&
                    long.TryParse(sizeToken.ToString(), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out long size)
                    ? size
                    : (long?)null;
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return null;
            }
        }

        /// <summary>Returns the number of bytes the server has persisted, from the Range header of a 308 response.</summary>
        private long ReadPersistedBytes(HttpResponseMessage response)
        {
            string range = response.Headers.TryGetValues("Range", out var values) ? values.FirstOrDefault() : null;
            return GetNextByte(range);
        }

        /// <summary>Raises <see cref="ProgressChanged"/> for a manual operation result and returns that result.</summary>
        private IUploadProgress ReportManualProgress(UploadStatus status, long bytesSent)
        {
            var progress = new ResumableUploadProgress(status, bytesSent);
            UpdateProgress(progress);
            return progress;
        }

        /// <summary>Logs and reports a cancelled manual operation. The caller rethrows.</summary>
        private void ReportManualCancellation(OperationCanceledException ex)
        {
            Logger.Error(ex, "MediaUpload[{0}] - Task was canceled", RedactedSessionUri);
            UpdateProgress(new ResumableUploadProgress(ex, BytesServerReceived));
        }

        /// <summary>Logs and reports a failed manual operation, and returns the failed progress.</summary>
        /// <param name="ex">The failure.</param>
        /// <param name="operation">What was being done, for the log message (for example "uploading chunk").</param>
        private IUploadProgress ReportManualFailure(Exception ex, string operation)
        {
            Logger.Error(ex, "MediaUpload[{0}] - Exception occurred while {1}", RedactedSessionUri, operation);
            var progress = new ResumableUploadProgress(ex, BytesServerReceived);
            UpdateProgress(progress);
            return progress;
        }

        /// <summary>
        /// Validates the size of a manual chunk against the upload rules. Throws <see cref="ArgumentException"/> on any
        /// violation; nothing has been sent at this point.
        /// </summary>
        private static void ValidateManualChunk(long chunkLength, long chunkStart, bool isFinalChunk, long? totalKnownSize)
        {
            if (chunkStart > long.MaxValue - chunkLength)
            {
                // chunkStart + chunkLength would overflow and produce a negative Content-Range.
                throw new ArgumentOutOfRangeException("rangeStart",
                    $"The chunk starting at byte {chunkStart} with {chunkLength} bytes would end beyond the maximum supported offset.");
            }
            if (!isFinalChunk && (chunkLength <= 0 || chunkLength % MinimumChunkSize != 0))
            {
                throw new ArgumentException(
                    $"Intermediate chunk size ({chunkLength} bytes) must be a positive multiple of 256 KiB (262,144 bytes). " +
                    "Only the final chunk can have an arbitrary byte size.", "chunkStream");
            }
            if (!isFinalChunk && totalKnownSize.HasValue && chunkStart + chunkLength >= totalKnownSize.Value)
            {
                throw new ArgumentException(
                    $"An intermediate chunk ending at byte {chunkStart + chunkLength} would reach or exceed {nameof(totalKnownSize)} " +
                    $"({totalKnownSize.Value} bytes). Mark the last chunk with isFinalChunk: true.", nameof(totalKnownSize));
            }
            if (isFinalChunk && totalKnownSize.HasValue && totalKnownSize.Value != chunkStart + chunkLength)
            {
                throw new ArgumentException(
                    $"The specified {nameof(totalKnownSize)} ({totalKnownSize.Value} bytes) does not match the final total size ({chunkStart + chunkLength} bytes).",
                    nameof(totalKnownSize));
            }
            if (chunkLength == 0 && isFinalChunk && !totalKnownSize.HasValue)
            {
                // An empty final chunk finalizes the object. Require the caller to state the total size so that a
                // consumed or un-rewound stream can never silently truncate the object.
                throw new ArgumentException(
                    "The final chunk is empty. To finalize without further data, pass totalKnownSize or call FinalizeUploadAsync. " +
                    "If you are retrying a failed chunk, make sure the stream is positioned at the start of the chunk.",
                    "chunkStream");
            }
        }

        /// <summary>
        /// A stream wrapper that delegates all operations to an underlying stream but does not dispose it.
        /// </summary>
        private class NonDisposingStreamWrapper : Stream
        {
            private readonly Stream _inner;

            public NonDisposingStreamWrapper(Stream inner)
            {
                _inner = inner;
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => _inner.Length;
            public override long Position
            {
                get => _inner.Position;
                set => _inner.Position = value;
            }
            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.ReadAsync(buffer, offset, count, cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void SetLength(long value) => _inner.SetLength(value);
            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.WriteAsync(buffer, offset, count, cancellationToken);
            public override void Close() { }
            protected override void Dispose(bool disposing) { }
        }

        /// <summary>
        /// Uploads a discrete chunk of data to an active resumable upload session without assuming the entire stream has finished.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Non-final chunks (<paramref name="isFinalChunk"/> is <c>false</c>) must have a byte length that is an exact multiple
        /// of 256 KiB (<see cref="MinimumChunkSize"/>, 262,144 bytes). The final chunk (<paramref name="isFinalChunk"/> is <c>true</c>)
        /// may be of any arbitrary byte size.
        /// </para>
        /// <para>
        /// If <paramref name="rangeStart"/> is specified, the chunk is uploaded starting at that byte offset. If <paramref name="rangeStart"/>
        /// is <c>null</c>, the byte offset most recently reported by the server to this instance is used (0 for a new instance).
        /// </para>
        /// <para>
        /// The provided <paramref name="chunkStream"/> will not be closed or disposed by this operation.
        /// If the upload fails, a seekable <paramref name="chunkStream"/> is repositioned to where the chunk starts, so the
        /// call can be retried with the same stream. If the server persists only part of the chunk, the stream is positioned
        /// at the first byte that was not persisted. An empty final chunk requires <paramref name="totalKnownSize"/>.
        /// </para>
        /// <para>
        /// The chunk is everything from the stream's current position to its end. To upload part of a larger stream (for
        /// example one section of a file), pass a stream that is limited to that section.
        /// </para>
        /// <para>
        /// A non-seekable <paramref name="chunkStream"/> is read into memory before anything is sent, and must not be longer
        /// than <see cref="ChunkSize"/>. Its data is consumed even if the call fails, including when the chunk is rejected
        /// as invalid or the server persists only part of it, so the caller must keep its own copy of the data to retry.
        /// </para>
        /// <para>
        /// <see cref="UploadStreamInterceptor"/> is not invoked for manual chunk uploads.
        /// </para>
        /// </remarks>
        /// <param name="chunkStream">The stream containing data for this chunk. Must not be null.</param>
        /// <param name="isFinalChunk"><c>true</c> if this is the final chunk completing the upload; <c>false</c> if more chunks follow.</param>
        /// <param name="totalKnownSize">The total known size of the object if known upfront, or <c>null</c> if unknown.</param>
        /// <param name="rangeStart">
        /// The starting byte offset for this chunk, or <c>null</c> to use the byte offset most recently reported by the server to this instance.
        /// </param>
        /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
        /// <exception cref="ArgumentException">The chunk violates the size rules, the stream is positioned past its end, or the sizes are inconsistent. Nothing is sent.</exception>
        /// <exception cref="InvalidOperationException">No upload session has been initiated, or the session URI is not absolute. Nothing is sent.</exception>
        public async Task<IUploadProgress> UploadChunkAsync(
            Stream chunkStream,
            bool isFinalChunk,
            long? totalKnownSize = null,
            long? rangeStart = null,
            CancellationToken cancellationToken = default)
        {
            chunkStream.ThrowIfNull(nameof(chunkStream));
            if (totalKnownSize < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(totalKnownSize), "Total known size must be non-negative.");
            }
            if (rangeStart < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rangeStart), "Range start must be non-negative.");
            }
            GetManualSessionUriOrThrow();
            bool finalizeWithoutData = false;
            long startPosition = chunkStream.CanSeek ? chunkStream.Position : -1;
            bool streamPositionHandled = false;
            long chunkLength;
            HttpContent nonSeekableContent = null;

            if (chunkStream.CanSeek)
            {
                chunkLength = chunkStream.Length - chunkStream.Position;
                if (chunkLength < 0)
                {
                    throw new ArgumentException(
                        $"The stream position ({chunkStream.Position}) is beyond the end of the stream ({chunkStream.Length}).",
                        nameof(chunkStream));
                }
            }
            else
            {
                // A non-seekable stream must be buffered to learn its length. Nothing has been sent yet.
                var uploadBuffer = new UploadBuffer(this, ChunkSize + 1);
                bool reachedEof = await uploadBuffer.PopulateFromStreamAsync(chunkStream, cancellationToken).ConfigureAwait(false);
                if (!reachedEof)
                {
                    throw new ArgumentException(
                        $"Non-seekable chunk stream exceeds the configured ChunkSize ({ChunkSize} bytes). " +
                        "Increase ChunkSize or pass a stream bounded to the chunk size.", nameof(chunkStream));
                }
                nonSeekableContent = uploadBuffer.CreateContent(out int bufferedLength);
                chunkLength = bufferedLength;
            }

            long chunkStart = rangeStart ?? BytesServerReceived;
            try
            {
                ValidateManualChunk(chunkLength, chunkStart, isFinalChunk, totalKnownSize);
            }
            catch
            {
                nonSeekableContent?.Dispose();
                throw;
            }

            HttpContent content = nonSeekableContent ?? new StreamContent(new NonDisposingStreamWrapper(chunkStream));
            try
            {
                if (chunkLength == 0 && isFinalChunk)
                {
                    content.Dispose();
                    finalizeWithoutData = true;
                    return await FinalizeUploadAsync(chunkStart, cancellationToken).ConfigureAwait(false);
                }

                long chunkEnd = chunkStart + chunkLength - 1;

                string totalLengthStr;
                if (isFinalChunk)
                {
                    totalLengthStr = (chunkStart + chunkLength).ToString();
                }
                else
                {
                    totalLengthStr = totalKnownSize?.ToString() ?? "*";
                }

                using var request = new HttpRequestMessage(HttpMethod.Put, ManualUploadUri);
                request.Content = content;
                request.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes {chunkStart}-{chunkEnd}/{totalLengthStr}");
                cancellationToken.ThrowIfCancellationRequested();

                if (isFinalChunk)
                {
                    LastRequestExecuting?.Invoke(request);
                }

                Logger.Debug("MediaUpload[{0}] - Uploading chunk bytes={1}-{2}/{3}", RedactedSessionUri, chunkStart, chunkEnd, totalLengthStr);

                using HttpResponseMessage response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == (HttpStatusCode)308)
                {
                    BytesServerReceived = ReadPersistedBytes(response);
                    BytesClientSent = BytesServerReceived;
                    if (startPosition >= 0 && BytesServerReceived != chunkStart + chunkLength)
                    {
                        // The server persisted only part of the chunk: move to the first byte it did not persist, so
                        // the caller can resend the rest with rangeStart = BytesSent.
                        long persistedFromChunk = Math.Max(0, Math.Min(chunkLength, BytesServerReceived - chunkStart));
                        chunkStream.Position = startPosition + persistedFromChunk;
                    }
                    streamPositionHandled = true;
                    return ReportManualProgress(UploadStatus.Uploading, BytesServerReceived);
                }
                else if (response.IsSuccessStatusCode)
                {
                    // A 2xx can also mean the session was already finalized (e.g. by another process) with a different
                    // size, in which case this chunk was not stored; never report that as Completed.
                    long? serverSize = await TryReadCompletedSizeAsync(response).ConfigureAwait(false);
                    if (serverSize.HasValue && serverSize.Value != chunkStart + chunkLength)
                    {
                        throw new InvalidOperationException(
                            $"The upload session was already finalized with {serverSize.Value} bytes; this chunk (ending at byte {chunkStart + chunkLength}) was not uploaded.");
                    }

                    streamPositionHandled = true;
                    StreamLength = chunkStart + chunkLength;
                    MediaCompleted(response);
                    return ReportManualProgress(UploadStatus.Completed, BytesServerReceived);
                }
                else
                {
                    throw await ExceptionForResponseAsync(response).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (finalizeWithoutData)
            {
                // The cancellation came from FinalizeUploadAsync (empty final chunk), which has already
                // logged it and raised ProgressChanged. Rethrow without reporting it again.
                throw;
            }
            catch (OperationCanceledException ex)
            {
                ReportManualCancellation(ex);
                throw;
            }
            catch (Exception ex)
            {
                return ReportManualFailure(ex, "uploading chunk");
            }
            finally
            {
                // On any failure (exception, cancellation, error status), put the stream back where the chunk starts.
                if (!streamPositionHandled && startPosition >= 0 && chunkStream.CanSeek)
                {
                    chunkStream.Position = startPosition;
                }
            }
        }

        /// <summary>
        /// Synchronous wrapper for <see cref="UploadChunkAsync(Stream, bool, long?, long?, CancellationToken)"/>.
        /// </summary>
        /// <param name="chunkStream">The stream containing data for this chunk. Must not be null.</param>
        /// <param name="isFinalChunk"><c>true</c> if this is the final chunk completing the upload; <c>false</c> if more chunks follow.</param>
        /// <param name="totalKnownSize">The total known size of the object if known upfront, or <c>null</c> if unknown.</param>
        /// <param name="rangeStart">
        /// The starting byte offset for this chunk, or <c>null</c> to use the byte offset most recently reported by the server to this instance.
        /// </param>
        public IUploadProgress UploadChunk(Stream chunkStream, bool isFinalChunk, long? totalKnownSize = null, long? rangeStart = null)
        {
            return UploadChunkAsync(chunkStream, isFinalChunk, totalKnownSize, rangeStart, CancellationToken.None).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Finalizes an active resumable upload session when all data bytes were already uploaded in prior intermediate chunks.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This sends an empty body request with a <c>Content-Range: bytes */TOTAL</c> header to commit and finalize the upload.
        /// </para>
        /// <para>
        /// If the server has received fewer than <paramref name="totalSize"/> bytes, the upload is not finalized: the returned
        /// progress has status <see cref="UploadStatus.Uploading"/> and <see cref="IUploadProgress.BytesSent"/> set to the number
        /// of bytes the server has. Upload the missing bytes and call this method again. If the session was already finalized
        /// with a different size, the returned progress has status <see cref="UploadStatus.Failed"/>.
        /// </para>
        /// </remarks>
        /// <param name="totalSize">The total size of the uploaded object in bytes. Must be non-negative.</param>
        /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
        /// <exception cref="InvalidOperationException">No upload session has been initiated, or the session URI is not absolute. Nothing is sent.</exception>
        public async Task<IUploadProgress> FinalizeUploadAsync(long totalSize, CancellationToken cancellationToken = default)
        {
            if (totalSize < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(totalSize), "Total size must be non-negative.");
            }
            GetManualSessionUriOrThrow();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, ManualUploadUri);
                request.SetEmptyContent().Headers.TryAddWithoutValidation("Content-Range", $"bytes */{totalSize}");
                cancellationToken.ThrowIfCancellationRequested();

                LastRequestExecuting?.Invoke(request);

                using HttpResponseMessage response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == (HttpStatusCode)308)
                {
                    // The server has fewer than totalSize bytes, so the upload was not finalized. Report how many bytes
                    // it has, so the caller can upload the missing bytes and finalize again.
                    BytesServerReceived = ReadPersistedBytes(response);
                    return ReportManualProgress(UploadStatus.Uploading, BytesServerReceived);
                }
                else if (response.IsSuccessStatusCode)
                {
                    // A 2xx can also mean the session was already finalized (e.g. by another process) with a different
                    // size; never report that as a successful finalization at totalSize.
                    long? serverSize = await TryReadCompletedSizeAsync(response).ConfigureAwait(false);
                    if (serverSize.HasValue && serverSize.Value != totalSize)
                    {
                        throw new InvalidOperationException(
                            $"The upload session was already finalized with {serverSize.Value} bytes, not {totalSize} bytes.");
                    }
                    StreamLength = totalSize;
                    MediaCompleted(response);
                    return ReportManualProgress(UploadStatus.Completed, totalSize);
                }
                else
                {
                    throw await ExceptionForResponseAsync(response).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex)
            {
                ReportManualCancellation(ex);
                throw;
            }
            catch (Exception ex)
            {
                return ReportManualFailure(ex, "finalizing media");
            }
        }

        /// <summary>
        /// Synchronous wrapper for <see cref="FinalizeUploadAsync(long, CancellationToken)"/>.
        /// </summary>
        /// <param name="totalSize">The total size of the uploaded object in bytes. Must be non-negative.</param>
        public IUploadProgress FinalizeUpload(long totalSize)
        {
            return FinalizeUploadAsync(totalSize, CancellationToken.None).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Queries the upload session for the current upload status and committed byte offset on the server.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Sends an empty body request with a <c>Content-Range: bytes */*</c> header to determine how many bytes have been
        /// successfully persisted or whether the upload has already been finalized.
        /// </para>
        /// <para>
        /// The returned <see cref="IUploadProgress"/> indicates the state of the session:
        /// <list type="bullet">
        /// <item><description><see cref="UploadStatus.Uploading"/> if the session is still in progress (<c>308 Resume Incomplete</c>), with <see cref="IUploadProgress.BytesSent"/> set to the committed byte offset.</description></item>
        /// <item><description><see cref="UploadStatus.Completed"/> if the upload was already finalized on the server, with <see cref="IUploadProgress.BytesSent"/> set to the object size reported by the server (or the last offset known to this instance if the server does not report a size).</description></item>
        /// <item><description><see cref="UploadStatus.Failed"/> if an error occurred, with <see cref="IUploadProgress.Exception"/> containing the cause of the failure.</description></item>
        /// </list>
        /// </para>
        /// </remarks>
        /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
        /// <returns>A task representing the asynchronous operation, returning the <see cref="IUploadProgress"/> of the upload session.</returns>
        /// <exception cref="InvalidOperationException">No upload session has been initiated, or the session URI is not absolute. Nothing is sent.</exception>
        public async Task<IUploadProgress> QueryUploadStatusAsync(CancellationToken cancellationToken = default)
        {
            GetManualSessionUriOrThrow();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, ManualUploadUri);
                request.SetEmptyContent().Headers.TryAddWithoutValidation("Content-Range", "bytes */*");

                using HttpResponseMessage response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

                if (response.StatusCode == (HttpStatusCode)308)
                {
                    BytesServerReceived = ReadPersistedBytes(response);
                    return ReportManualProgress(UploadStatus.Uploading, BytesServerReceived);
                }
                else if (response.IsSuccessStatusCode)
                {
                    long? serverSize = await TryReadCompletedSizeAsync(response).ConfigureAwait(false);
                    StreamLength = serverSize ?? BytesServerReceived;
                    if (Progress?.Status == UploadStatus.Completed)
                    {
                        // Completion was already processed (and ResponseReceived raised) by this instance; a status query
                        // only refreshes the size, it doesn't process the response again.
                        BytesServerReceived = StreamLength;
                    }
                    else
                    {
                        MediaCompleted(response);
                    }
                    return ReportManualProgress(UploadStatus.Completed, BytesServerReceived);
                }
                else
                {
                    throw await ExceptionForResponseAsync(response).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex)
            {
                ReportManualCancellation(ex);
                throw;
            }
            catch (Exception ex)
            {
                return ReportManualFailure(ex, "querying upload status");
            }
        }

        /// <summary>
        /// Synchronous wrapper for <see cref="QueryUploadStatusAsync(CancellationToken)"/>.
        /// </summary>
        /// <returns>The <see cref="IUploadProgress"/> of the upload session.</returns>
        public IUploadProgress QueryUploadStatus() =>
            QueryUploadStatusAsync(CancellationToken.None).GetAwaiter().GetResult();

        #endregion
    }

    /// <summary>
    /// Media upload which uses Google's resumable media upload protocol to upload data.
    /// </summary>
    /// <remarks>
    /// See: https://developers.google.com/drive/manage-uploads#resumable for more information on the protocol.
    /// </remarks>
    /// <typeparam name="TRequest">
    /// The type of the body of this request. Generally this should be the metadata related to the content to be 
    /// uploaded. Must be serializable to/from JSON.
    /// </typeparam>
    public class ResumableUpload<TRequest> : ResumableUpload
    {
        #region Constants

        /// <summary>Payload description headers, describing the content itself.</summary>
        private const string PayloadContentTypeHeader = "X-Upload-Content-Type";

        /// <summary>Payload description headers, describing the content itself.</summary>
        private const string PayloadContentLengthHeader = "X-Upload-Content-Length";

        /// <summary>Specify the type of this upload (this class supports resumable only).</summary>
        private const string UploadType = "uploadType";

        /// <summary>The uploadType parameter value for resumable uploads.</summary>
        private const string Resumable = "resumable";

        #endregion // Constants

        #region Construction

        /// <summary>
        /// Create a resumable upload instance with the required parameters.
        /// </summary>
        /// <param name="service">The client service.</param>
        /// <param name="path">The path for this media upload method.</param>
        /// <param name="httpMethod">The HTTP method to start this upload.</param>
        /// <param name="contentStream">The stream containing the content to upload.</param>
        /// <param name="contentType">Content type of the content to be uploaded. Some services
        /// may allow this to be null; others require a content type to be specified and will
        /// fail when the upload is started if the value is null.</param>
        /// <remarks>
        /// Caller is responsible for maintaining the <paramref name="contentStream"/> open until the upload is 
        /// completed.
        /// Caller is responsible for closing the <paramref name="contentStream"/>.
        /// </remarks>
        protected ResumableUpload(IClientService service, string path, string httpMethod, Stream contentStream, string contentType)
            : base(contentStream,
                   new ResumableUploadOptions
                   {
                       HttpClient = service.HttpClient,
                       Serializer = service.Serializer,
                       ServiceName = service.Name
                   })
        {
            service.ThrowIfNull(nameof(service));
            path.ThrowIfNull(nameof(path));
            httpMethod.ThrowIfNullOrEmpty(nameof(httpMethod));
            contentStream.ThrowIfNull(nameof(contentStream));

            this.Service = service;
            this.Path = path;
            this.HttpMethod = httpMethod;
            this.ContentType = contentType;
        }

        #endregion // Construction

        #region Properties

        /// <summary>Gets or sets the service.</summary>
        public IClientService Service { get; private set; }

        /// <summary>
        /// Gets or sets the path of the method (combined with
        /// <see cref="Google.Apis.Services.IClientService.BaseUri"/>) to produce 
        /// absolute Uri. 
        /// </summary>
        public string Path { get; private set; }

        /// <summary>Gets or sets the HTTP method of this upload (used to initialize the upload).</summary>
        public string HttpMethod { get; private set; }

        /// <summary>Gets or sets the stream's Content-Type.</summary>
        public string ContentType { get; private set; }

        /// <summary>Gets or sets the body of this request.</summary>
        public TRequest Body { get; set; }

        #endregion // Properties

        #region Upload Implementation

        /// <inheritdoc/>
        public override async Task<Uri> InitiateSessionAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            HttpRequestMessage request = CreateInitializeRequest();
            Options?.ModifySessionInitiationRequest?.Invoke(request);
            var response = await Service.HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw await ExceptionForResponseAsync(response).ConfigureAwait(false);
            }
            ManualSessionUri = response.Headers.Location;
            return ManualSessionUri;
        }

        /// <summary>Creates a request to initialize a request.</summary>
        private HttpRequestMessage CreateInitializeRequest()
        {
            var builder = new RequestBuilder()
            {
                BaseUri = new Uri(Service.BaseUri),
                Path = Path,
                Method = HttpMethod,
            };

            // init parameters
            builder.AddParameter(RequestParameterType.Query, "key", Service.ApiKey);
            builder.AddParameter(RequestParameterType.Query, UploadType, Resumable);
            SetAllPropertyValues(builder);

            HttpRequestMessage request = builder.CreateRequest();
            if (ContentType != null)
            {
                request.Headers.Add(PayloadContentTypeHeader, ContentType);
            }

            // if the length is unknown at the time of this request, omit "X-Upload-Content-Length" header
            if (ContentStream.CanSeek)
            {
                request.Headers.Add(PayloadContentLengthHeader, StreamLength.ToString());
            }

            Service.SetRequestSerailizedContent(request, Body);
            return request;
        }

        /// <summary>
        /// Reflectively enumerate the properties of this object looking for all properties containing the 
        /// RequestParameterAttribute and copy their values into the request builder.
        /// </summary>
        private void SetAllPropertyValues(RequestBuilder requestBuilder)
        {
            foreach (var property in ApplicationContext.RequestParameterProvider(GetType()))
            {
                // We know these properties have this attribute.
                var attribute = Utilities.GetCustomAttribute<RequestParameterAttribute>(property);

                string name = attribute.Name ?? property.Name.ToLowerInvariant();
                object value = property.GetValue(this, null);
                if (value != null)
                {
                    var valueAsEnumerable = value as IEnumerable;
                    if (!(value is string) && valueAsEnumerable != null)
                    {
                        foreach (var elem in valueAsEnumerable)
                        {
                            requestBuilder.AddParameter(attribute.Type, name, Utilities.ConvertToString(elem));
                        }
                    }
                    else
                    {
                        // Otherwise just convert it to a string.
                        requestBuilder.AddParameter(attribute.Type, name, Utilities.ConvertToString(value));
                    }
                }
            }
        }

        #endregion Upload Implementation
    }

    /// <summary>
    /// Media upload which uses Google's resumable media upload protocol to upload data.
    /// The version with two types contains both a request object and a response object.
    /// </summary>
    /// <remarks>
    /// See: https://developers.google.com/gdata/docs/resumable_upload for
    /// information on the protocol.
    /// </remarks>
    /// <typeparam name="TRequest">
    /// The type of the body of this request. Generally this should be the metadata related 
    /// to the content to be uploaded. Must be serializable to/from JSON.
    /// </typeparam>
    /// <typeparam name="TResponse">
    /// The type of the response body.
    /// </typeparam>
    public class ResumableUpload<TRequest, TResponse> : ResumableUpload<TRequest>
    {
        #region Construction

        /// <summary>
        /// Create a resumable upload instance with the required parameters.
        /// </summary>
        /// <param name="service">The client service.</param>
        /// <param name="path">The path for this media upload method.</param>
        /// <param name="httpMethod">The HTTP method to start this upload.</param>
        /// <param name="contentStream">The stream containing the content to upload.</param>
        /// <param name="contentType">Content type of the content to be uploaded.</param>
        /// <remarks>
        /// Considerations regarding <paramref name="contentStream"/>:
        /// <list type="bullet">
        /// <item><description>
        /// If <paramref name="contentStream"/> is seekable, then the stream position will be reset to
        /// <c>0</c> before reading commences. If <paramref name="contentStream"/> is not
        /// seekable, then it will be read from its current position.
        /// </description></item>
        /// <item><description>
        /// Caller is responsible for maintaining the <paramref name="contentStream"/> open until the 
        /// upload is completed.
        /// </description></item>
        /// <item><description>
        /// Caller is responsible for closing the <paramref name="contentStream"/>.
        /// </description></item>
        /// </list>
        /// </remarks>
        protected ResumableUpload(IClientService service, string path, string httpMethod,
            Stream contentStream, string contentType)
            : base(service, path, httpMethod, contentStream, contentType) { }

        #endregion // Construction

        #region Properties

        /// <summary>
        /// The response body.
        /// </summary>
        /// <remarks>
        /// This property will be set during upload. The <see cref="ResponseReceived"/> event
        /// is triggered when this has been set.
        /// </remarks>
        public TResponse ResponseBody { get; private set; }

        #endregion // Properties

        #region Events

        /// <summary>Event which is called when the response metadata is processed.</summary>
        public event Action<TResponse> ResponseReceived;

        #endregion // Events

        #region Overrides

        /// <summary>Process the response body </summary>
        protected override void ProcessResponse(HttpResponseMessage response)
        {
            base.ProcessResponse(response);
            ResponseBody = Service.DeserializeResponse<TResponse>(response).Result;

            ResponseReceived?.Invoke(ResponseBody);
        }

        #endregion // Overrides
    }
}
