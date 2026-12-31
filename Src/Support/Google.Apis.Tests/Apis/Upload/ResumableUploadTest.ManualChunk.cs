// Copyright 2026 Google LLC
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using Google.Apis.Tests.Mocks;
using Google.Apis.Upload;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Google.Apis.Tests.Apis.Upload
{
    public partial class ResumableUploadTest
    {
        private class ManualChunkServer : TestServer.Handler
        {
            public List<byte> ReceivedBytes { get; } = new List<byte>();
            public List<string> ReceivedContentRanges { get; } = new List<string>();
            public int? ForcedErrorStatusCode { get; set; }
            /// <summary>If set, the server persists at most this many bytes in total (simulates a partial persist).</summary>
            public int? MaxPersistedBytes { get; set; }
            /// <summary>Set once the upload is finalized; afterwards every request is answered with 200 and the object.</summary>
            public bool IsCompleted { get; private set; }
            /// <summary>If set, finalize requests ("bytes */N") are answered with 308 and the persisted range instead of completing.</summary>
            public bool FinalizeIncomplete { get; set; }
            /// <summary>
            /// The number of upcoming upload requests to answer with 503 (after reading and discarding the body), to
            /// simulate a transient server error that the client's back-off handler retries.
            /// </summary>
            public int TransientErrorsRemaining { get; set; }
            private byte[] CompletedBody() =>
                Encoding.UTF8.GetBytes($"{{\"id\":\"test-object\",\"size\":\"{ReceivedBytes.Count}\"}}");
            public ManualChunkServer(TestServer server) : base(server) { }

            protected override async Task<IEnumerable<byte>> HandleCall(HttpListenerRequest request, HttpListenerResponse response)
            {
                switch (RemovePrefix(request.Url.PathAndQuery))
                {
                    case "ManualChunk?uploadType=resumable":
                        response.Headers[HttpResponseHeader.Location] = $"{HttpPrefix}{UploadPath}";
                        return null;

                    case UploadPath:
                        string contentRange = request.Headers["Content-Range"];
                        ReceivedContentRanges.Add(contentRange);
                        if (ForcedErrorStatusCode.HasValue)
                        {
                            response.StatusCode = ForcedErrorStatusCode.Value;
                            return Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"Simulated server error\"}}");
                        }

                        var bytesStream = new MemoryStream();
                        await request.InputStream.CopyToAsync(bytesStream);
                        var data = bytesStream.ToArray();
                        if (TransientErrorsRemaining > 0)
                        {
                            // Nothing from this request is persisted.
                            TransientErrorsRemaining--;
                            response.StatusCode = 503;
                            return Encoding.UTF8.GetBytes("{\"error\":{\"code\":503,\"message\":\"Simulated transient error\"}}");
                        }
                        if (IsCompleted)
                        {
                            response.StatusCode = 200;
                            return CompletedBody();
                        }
                        if (MaxPersistedBytes.HasValue && ReceivedBytes.Count + data.Length > MaxPersistedBytes.Value)
                        {
                            // Keep only the bytes that fit under the limit, so the 308 Range header reports a partial persist.
                            Array.Resize(ref data, Math.Max(0, MaxPersistedBytes.Value - ReceivedBytes.Count));
                        }
                        ReceivedBytes.AddRange(data);

                        // If Content-Range ends with /*, it covers both intermediate chunks ("bytes a-b/*") and status queries ("bytes */*"), return 308.
                        if (contentRange != null && contentRange.EndsWith("/*", StringComparison.Ordinal))
                        {
                            response.StatusCode = 308;
                            if (ReceivedBytes.Count > 0)
                            {
                                response.AddHeader("Range", $"bytes=0-{ReceivedBytes.Count - 1}");
                            }
                            return null;
                        }

                        // Simulates a finalize request when the server holds fewer than N bytes.
                        if (FinalizeIncomplete && contentRange != null && contentRange.StartsWith("bytes */", StringComparison.Ordinal))
                        {
                            response.StatusCode = 308;
                            if (ReceivedBytes.Count > 0)
                            {
                                response.AddHeader("Range", $"bytes=0-{ReceivedBytes.Count - 1}");
                            }
                            return null;
                        }

                        // Otherwise it's a final chunk or finalize call
                        IsCompleted = true;
                        response.StatusCode = 200;
                        return CompletedBody();

                    default:
                        throw new InvalidOperationException($"Unexpected request path: {request.Url.PathAndQuery}");
                }
            }
        }

        /// <summary>Response type matching the ManualChunkServer completion body.</summary>
        private class ManualChunkObject
        {
            public string Id { get; set; }
            public string Size { get; set; }
        }

        /// <summary>
        /// Creates an uploader for an initiated session that uses the service's HTTP client, which retries 503
        /// responses with exponential back-off (the default for a client service, and what StorageClient uses).
        /// </summary>
        private static async Task<ResumableUpload> CreateRetryingUploaderAsync(MockClientService service)
        {
            var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
            var sessionUri = await tmpUploader.InitiateSessionAsync();
            return ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null,
                new ResumableUploadOptions { HttpClient = service.HttpClient });
        }

        private static byte[] CreatePatternedData(int length)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                data[i] = (byte)(i % 251);
            }
            return data;
        }

        [Fact]
        public async Task TestUploadChunk_IntermediateChunk256KiB_Success()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                Assert.NotNull(sessionUri);

                // 256 KiB chunk
                byte[] chunkData = new byte[ResumableUpload.MinimumChunkSize];
                for (int i = 0; i < chunkData.Length; i++)
                {
                    chunkData[i] = (byte)(i % 256);
                }

                using var chunkStream = new MemoryStream(chunkData);
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, chunkStream);
                var progress = await uploader.UploadChunkAsync(chunkStream, isFinalChunk: false);

                Assert.Equal(UploadStatus.Uploading, progress.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize, progress.BytesSent);
                Assert.Single(server.ReceivedContentRanges);
                Assert.Equal($"bytes 0-{ResumableUpload.MinimumChunkSize - 1}/*", server.ReceivedContentRanges[0]);
                Assert.Equal(chunkData, server.ReceivedBytes.ToArray());
            }
        }

        [Fact]
        public async Task TestUploadChunk_UnalignedIntermediateChunk_Throws()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();

                // 1000 bytes (not a multiple of 256 KiB)
                byte[] unalignedData = new byte[1000];
                using var chunkStream = new MemoryStream(unalignedData);
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, chunkStream);

                var ex = await Assert.ThrowsAsync<ArgumentException>(() => uploader.UploadChunkAsync(chunkStream, isFinalChunk: false));
                Assert.Contains("256 KiB", ex.Message);
                Assert.Empty(server.ReceivedContentRanges);
            }
        }

        [Fact]
        public async Task TestUploadChunk_FinalChunkArbitrarySize_Success()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();

                // Final chunk of arbitrary size (100 bytes)
                byte[] finalData = new byte[100];
                using var chunkStream = new MemoryStream(finalData);
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, chunkStream);

                var progress = await uploader.UploadChunkAsync(chunkStream, isFinalChunk: true);

                Assert.Equal(UploadStatus.Completed, progress.Status);
                Assert.Equal(100, progress.BytesSent);
                Assert.Single(server.ReceivedContentRanges);
                Assert.Equal("bytes 0-99/100", server.ReceivedContentRanges[0]);
            }
        }

        [Fact]
        public async Task TestUploadChunk_MultiChunkSequence_Success()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                // Chunk 1: 256 KiB
                byte[] chunk1 = new byte[ResumableUpload.MinimumChunkSize];
                using (var stream1 = new MemoryStream(chunk1))
                {
                    var p1 = await uploader.UploadChunkAsync(stream1, isFinalChunk: false);
                    Assert.Equal(UploadStatus.Uploading, p1.Status);
                    Assert.Equal(ResumableUpload.MinimumChunkSize, p1.BytesSent);
                }

                // Chunk 2: 512 KiB (2 * 256 KiB)
                byte[] chunk2 = new byte[2 * ResumableUpload.MinimumChunkSize];
                using (var stream2 = new MemoryStream(chunk2))
                {
                    var p2 = await uploader.UploadChunkAsync(stream2, isFinalChunk: false);
                    Assert.Equal(UploadStatus.Uploading, p2.Status);
                    Assert.Equal(3 * ResumableUpload.MinimumChunkSize, p2.BytesSent);
                }

                // Chunk 3: 50 bytes (Final chunk)
                byte[] chunk3 = new byte[50];
                using (var stream3 = new MemoryStream(chunk3))
                {
                    var p3 = await uploader.UploadChunkAsync(stream3, isFinalChunk: true);
                    Assert.Equal(UploadStatus.Completed, p3.Status);
                    Assert.Equal(3 * ResumableUpload.MinimumChunkSize + 50, p3.BytesSent);
                }

                Assert.Equal(3, server.ReceivedContentRanges.Count);
                Assert.Equal($"bytes 0-{ResumableUpload.MinimumChunkSize - 1}/*", server.ReceivedContentRanges[0]);
                Assert.Equal($"bytes {ResumableUpload.MinimumChunkSize}-{3 * ResumableUpload.MinimumChunkSize - 1}/*", server.ReceivedContentRanges[1]);
                Assert.Equal($"bytes {3 * ResumableUpload.MinimumChunkSize}-{3 * ResumableUpload.MinimumChunkSize + 49}/{3 * ResumableUpload.MinimumChunkSize + 50}", server.ReceivedContentRanges[2]);
            }
        }

        [Fact]
        public async Task TestUploadChunk_DoesNotDisposeCallerStream()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();

                byte[] chunkData = new byte[ResumableUpload.MinimumChunkSize];
                var callerStream = new MemoryStream(chunkData);
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, callerStream);

                var progress = await uploader.UploadChunkAsync(callerStream, isFinalChunk: false);

                Assert.Equal(UploadStatus.Uploading, progress.Status);

                // Ensure the caller stream is still usable and not disposed
                Assert.True(callerStream.CanRead);
                Assert.True(callerStream.CanSeek);
                callerStream.Position = 0;
                Assert.Equal(ResumableUpload.MinimumChunkSize, callerStream.Length);
            }
        }

        [Fact]
        public async Task TestUploadChunk_NonSeekableStream()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();

                byte[] chunkData = new byte[ResumableUpload.MinimumChunkSize];
                var nonSeekableStream = new UnknownSizeMemoryStream(chunkData);
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, nonSeekableStream);

                var progress = await uploader.UploadChunkAsync(nonSeekableStream, isFinalChunk: false);

                Assert.Equal(UploadStatus.Uploading, progress.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize, progress.BytesSent);
            }
        }

        [Fact]
        public async Task TestFinalizeUpload_SendsContentRangeBytesStarTotal()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                // Send 256 KiB intermediate chunk
                byte[] chunkData = new byte[ResumableUpload.MinimumChunkSize];
                using (var stream = new MemoryStream(chunkData))
                {
                    await uploader.UploadChunkAsync(stream, isFinalChunk: false);
                }

                // Finalize session with zero-byte finalization
                var finalizeProgress = await uploader.FinalizeUploadAsync(ResumableUpload.MinimumChunkSize);

                Assert.Equal(UploadStatus.Completed, finalizeProgress.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize, finalizeProgress.BytesSent);
                Assert.Equal(2, server.ReceivedContentRanges.Count);
                Assert.Equal($"bytes */{ResumableUpload.MinimumChunkSize}", server.ReceivedContentRanges[1]);
            }
        }

        [Fact]
        public async Task TestQueryUploadStatus_ParsesRangeHeader()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                // Send 256 KiB chunk
                byte[] chunkData = new byte[ResumableUpload.MinimumChunkSize];
                using (var stream = new MemoryStream(chunkData))
                {
                    await uploader.UploadChunkAsync(stream, isFinalChunk: false);
                }

                // Query current upload status and commited byte offset on the server
                var progress = await uploader.QueryUploadStatusAsync();

                Assert.Equal(ResumableUpload.MinimumChunkSize, progress.BytesSent);
                Assert.Equal(2, server.ReceivedContentRanges.Count);
                Assert.Equal("bytes */*", server.ReceivedContentRanges[1]);
            }
        }

        [Fact]
        public async Task TestUploadChunk_UninitiatedSession_Throws()
        {
            using (var service = new MockClientService("http://localhost/"))
            {
                var uploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                byte[] chunkData = new byte[ResumableUpload.MinimumChunkSize];
                using var stream = new MemoryStream(chunkData);

                await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.UploadChunkAsync(stream, isFinalChunk: false));
                await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.FinalizeUploadAsync(100));
                await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.QueryUploadStatusAsync());
            }
        }

        [Fact]
        public async Task TestSyncWrappers_WorkAsExpected()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                Assert.NotNull(sessionUri);

                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                byte[] chunkData = new byte[ResumableUpload.MinimumChunkSize];
                using var stream = new MemoryStream(chunkData);

                var progress = uploader.UploadChunk(stream, isFinalChunk: false);
                Assert.Equal(UploadStatus.Uploading, progress.Status);

                var status = uploader.QueryUploadStatus();
                Assert.Equal(ResumableUpload.MinimumChunkSize, status.BytesSent);

                var finalProgress = uploader.FinalizeUpload(ResumableUpload.MinimumChunkSize);
                Assert.Equal(UploadStatus.Completed, finalProgress.Status);
            }
        }

        [Fact]
        public async Task TestUploadChunk_ZeroByteIntermediateChunk_Throws()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();

                using var emptyStream = new MemoryStream(Array.Empty<byte>());
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, emptyStream);

                var ex = await Assert.ThrowsAsync<ArgumentException>(() => uploader.UploadChunkAsync(emptyStream, isFinalChunk: false));
                Assert.Contains("256 KiB", ex.Message);
                Assert.Empty(server.ReceivedContentRanges);
            }
        }

        [Fact]
        public async Task TestManualChunkOperations_ServerError_ReturnsFailedProgress()
        {
            using (var server = new ManualChunkServer(_server) { ForcedErrorStatusCode = 410 })
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                byte[] chunkData = new byte[ResumableUpload.MinimumChunkSize];
                using var stream = new MemoryStream(chunkData);

                var chunkProgress = await uploader.UploadChunkAsync(stream, isFinalChunk: false);
                Assert.NotNull(chunkProgress);
                Assert.Equal(UploadStatus.Failed, chunkProgress.Status);
                Assert.IsType<GoogleApiException>(chunkProgress.Exception);

                var finalizeProgress = await uploader.FinalizeUploadAsync(ResumableUpload.MinimumChunkSize);
                Assert.NotNull(finalizeProgress);
                Assert.Equal(UploadStatus.Failed, finalizeProgress.Status);
                Assert.IsType<GoogleApiException>(finalizeProgress.Exception);

                var statusProgress = await uploader.QueryUploadStatusAsync();
                Assert.NotNull(statusProgress);
                Assert.Equal(UploadStatus.Failed, statusProgress.Status);
                Assert.IsType<GoogleApiException>(statusProgress.Exception);
            }
        }

        [Fact]
        public async Task TestUploadChunk_NonSeekableStream_ExactChunkSize_Success()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();

                byte[] chunkData = new byte[ResumableUpload.MinimumChunkSize];
                var nonSeekableStream = new UnknownSizeMemoryStream(chunkData);
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, nonSeekableStream);
                uploader.ChunkSize = ResumableUpload.MinimumChunkSize; // Stream length == ChunkSize

                var progress = await uploader.UploadChunkAsync(nonSeekableStream, isFinalChunk: false);

                Assert.Equal(UploadStatus.Uploading, progress.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize, progress.BytesSent);
            }
        }

        [Fact]
        public async Task TestUploadChunk_MismatchedTotalKnownSizeOnFinalChunk_Throws()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();

                byte[] finalData = new byte[100];
                using var chunkStream = new MemoryStream(finalData);
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, chunkStream);

                await Assert.ThrowsAsync<ArgumentException>(() => uploader.UploadChunkAsync(chunkStream, isFinalChunk: true, totalKnownSize: 200));
                Assert.Empty(server.ReceivedContentRanges);
            }
        }

        [Fact]
        public async Task TestManualChunkOperations_CanceledToken_ThrowsOperationCanceledException()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                using var cts = new System.Threading.CancellationTokenSource();
                cts.Cancel();

                byte[] chunkData = new byte[ResumableUpload.MinimumChunkSize];
                using var stream = new MemoryStream(chunkData);

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    uploader.UploadChunkAsync(stream, isFinalChunk: false, cancellationToken: cts.Token));
                Assert.Equal(UploadStatus.Failed, uploader.GetProgress().Status);

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    uploader.FinalizeUploadAsync(ResumableUpload.MinimumChunkSize, cts.Token));
                Assert.Equal(UploadStatus.Failed, uploader.GetProgress().Status);

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    uploader.QueryUploadStatusAsync(cts.Token));
                Assert.Equal(UploadStatus.Failed, uploader.GetProgress().Status);
            }
        }

        [Fact]
        public async Task TestUploadChunk_CanceledZeroByteFinalChunk_ReportsProgressOnce()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                var events = new List<IUploadProgress>();
                uploader.ProgressChanged += events.Add;

                using var cts = new System.Threading.CancellationTokenSource();
                cts.Cancel();
                using var empty = new MemoryStream();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    uploader.UploadChunkAsync(empty, isFinalChunk: true, totalKnownSize: 0, rangeStart: 0, cancellationToken: cts.Token));

                var failed = Assert.Single(events);
                Assert.Equal(UploadStatus.Failed, failed.Status);
            }
        }

        [Fact]
        public async Task TestUploadChunk_FailedFinalChunk_RestoresStreamPositionAndRetryUploadsAllBytes()
        {
            using (var server = new ManualChunkServer(_server) { ForcedErrorStatusCode = 410 })
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                byte[] finalData = Encoding.UTF8.GetBytes("final bytes of the object");
                using var stream = new MemoryStream(finalData);

                var failed = await uploader.UploadChunkAsync(stream, isFinalChunk: true, rangeStart: 0);
                Assert.Equal(UploadStatus.Failed, failed.Status);
                Assert.Equal(0, stream.Position);

                server.ForcedErrorStatusCode = null;
                var retry = await uploader.UploadChunkAsync(stream, isFinalChunk: true, rangeStart: 0);

                Assert.Equal(UploadStatus.Completed, retry.Status);
                Assert.Equal(finalData, server.ReceivedBytes.ToArray());
            }
        }

        [Fact]
        public async Task TestUploadChunk_EmptyFinalChunkWithoutTotalSize_DoesNotFinalize()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                using var consumed = new MemoryStream(new byte[100]);
                consumed.Position = consumed.Length; // e.g. written but not rewound

                await Assert.ThrowsAsync<ArgumentException>(() => uploader.UploadChunkAsync(consumed, isFinalChunk: true, rangeStart: 0));
                Assert.Empty(server.ReceivedContentRanges);
            }
        }

        [Fact]
        public async Task TestUploadChunk_PartialPersist_RepositionsStreamToFirstUnpersistedByte()
        {
            using (var server = new ManualChunkServer(_server) { MaxPersistedBytes = ResumableUpload.MinimumChunkSize })
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                using var stream = new MemoryStream(new byte[2 * ResumableUpload.MinimumChunkSize]);
                var progress = await uploader.UploadChunkAsync(stream, isFinalChunk: false);

                Assert.Equal(UploadStatus.Uploading, progress.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize, progress.BytesSent);
                Assert.Equal(ResumableUpload.MinimumChunkSize, stream.Position);
            }
        }

        [Fact]
        public async Task TestCreateFromUploadUri_ResumeAsyncBehaviorUnchanged()
        {
            // Pre-existing behavior: with no upload in progress, ResumeAsync() starts a regular upload
            // (Starting event, data sent from offset 0) rather than querying the server first.
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();

                byte[] content = Encoding.UTF8.GetBytes("whole content");
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, new MemoryStream(content));
                var statuses = new List<UploadStatus>();
                uploader.ProgressChanged += p => statuses.Add(p.Status);

                var progress = await uploader.ResumeAsync();

                Assert.Equal(UploadStatus.Completed, progress.Status);
                Assert.Equal(UploadStatus.Starting, statuses[0]);
                Assert.Equal($"bytes 0-{content.Length - 1}/{content.Length}", server.ReceivedContentRanges[0]);
                Assert.Equal(content, server.ReceivedBytes.ToArray());
            }
        }

        [Fact]
        public async Task TestInitiateSessionAsync_ThenUploadChunkOnSameInstance_Works()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var uploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                await uploader.InitiateSessionAsync();

                using var chunk = new MemoryStream(new byte[ResumableUpload.MinimumChunkSize]);
                var progress = await uploader.UploadChunkAsync(chunk, isFinalChunk: false);

                Assert.Equal(UploadStatus.Uploading, progress.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize, progress.BytesSent);
            }
        }

        [Fact]
        public async Task TestQueryUploadStatus_CompletedSession_ReportsServerSizeNotContentStreamLength()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var writer = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);
                using (var chunk = new MemoryStream(new byte[ResumableUpload.MinimumChunkSize]))
                {
                    await writer.UploadChunkAsync(chunk, isFinalChunk: false);
                }
                using (var last = new MemoryStream(new byte[50]))
                {
                    await writer.UploadChunkAsync(last, isFinalChunk: true);
                }

                // A fresh instance (e.g. another process) created with an unrelated 100-byte content stream.
                var reader = ResumableUpload.CreateFromUploadUri(sessionUri, new MemoryStream(new byte[100]));
                var status = await reader.QueryUploadStatusAsync();

                Assert.Equal(UploadStatus.Completed, status.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize + 50, status.BytesSent);
            }
        }

        [Fact]
        public async Task TestQueryUploadStatus_CompletedSession_WithNullContentStream_ReportsServerSize()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                using (var last = new MemoryStream(new byte[100]))
                {
                    await ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null).UploadChunkAsync(last, isFinalChunk: true, rangeStart: 0);
                }

                var status = await ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null).QueryUploadStatusAsync();

                Assert.Equal(UploadStatus.Completed, status.Status);
                Assert.Equal(100, status.BytesSent);
            }
        }

        [Fact]
        public async Task TestFinalizeUpload_ServerHasFewerBytes_ReturnsUploadingWithPersistedOffset()
        {
            using (var server = new ManualChunkServer(_server) { FinalizeIncomplete = true })
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);
                using (var chunk = new MemoryStream(new byte[ResumableUpload.MinimumChunkSize]))
                {
                    await uploader.UploadChunkAsync(chunk, isFinalChunk: false);
                }

                // The caller claims 2 chunks were uploaded, but the server only has 1.
                var progress = await uploader.FinalizeUploadAsync(2 * ResumableUpload.MinimumChunkSize);

                Assert.Equal(UploadStatus.Uploading, progress.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize, progress.BytesSent);
                Assert.Null(progress.Exception);
            }
        }

        [Fact]
        public async Task TestFinalizeUpload_SessionAlreadyFinalizedWithDifferentSize_ReturnsFailed()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                using (var last = new MemoryStream(new byte[100]))
                {
                    // Another process finalized the object at 100 bytes.
                    await ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null).UploadChunkAsync(last, isFinalChunk: true, rangeStart: 0);
                }

                var progress = await ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null).FinalizeUploadAsync(200);

                Assert.Equal(UploadStatus.Failed, progress.Status);
                Assert.IsType<InvalidOperationException>(progress.Exception);
            }
        }

        [Fact]
        public async Task TestUploadChunk_SessionAlreadyFinalized_IntermediateChunk_ReturnsFailedNotCompleted()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                using (var last = new MemoryStream(new byte[100]))
                {
                    // Another process finalized the object at 100 bytes.
                    await ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null).UploadChunkAsync(last, isFinalChunk: true, rangeStart: 0);
                }

                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);
                using var lateChunk = new MemoryStream(new byte[ResumableUpload.MinimumChunkSize]);
                var progress = await uploader.UploadChunkAsync(lateChunk, isFinalChunk: false, rangeStart: 100);

                Assert.Equal(UploadStatus.Failed, progress.Status);
                Assert.IsType<InvalidOperationException>(progress.Exception);
                Assert.Equal(0, lateChunk.Position);
            }
        }

        [Fact]
        public async Task TestUploadChunk_SessionAlreadyFinalized_FinalChunk_ReturnsFailedNotCompleted()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                using (var last = new MemoryStream(new byte[100]))
                {
                    await ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null).UploadChunkAsync(last, isFinalChunk: true, rangeStart: 0);
                }

                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);
                using var lateFinal = new MemoryStream(new byte[50]);
                var progress = await uploader.UploadChunkAsync(lateFinal, isFinalChunk: true, rangeStart: 100);

                Assert.Equal(UploadStatus.Failed, progress.Status);
                Assert.IsType<InvalidOperationException>(progress.Exception);
                Assert.Equal(0, lateFinal.Position);
            }
        }

        [Fact]
        public async Task TestUploadChunk_PositionBeyondEndOfStream_ThrowsWithoutSending()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                using var stream = new MemoryStream(new byte[10]) { Position = 20 };
                await Assert.ThrowsAsync<ArgumentException>(() => uploader.UploadChunkAsync(stream, isFinalChunk: true, rangeStart: 0));
                Assert.Empty(server.ReceivedContentRanges);
            }
        }

        [Fact]
        public async Task TestUploadChunk_IntermediateChunkReachingTotalKnownSize_ThrowsWithoutSending()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);

                using var stream = new MemoryStream(new byte[ResumableUpload.MinimumChunkSize]);
                await Assert.ThrowsAsync<ArgumentException>(() => uploader.UploadChunkAsync(stream, isFinalChunk: false,
                    totalKnownSize: ResumableUpload.MinimumChunkSize, rangeStart: 0));
                Assert.Empty(server.ReceivedContentRanges);
            }
        }

        [Fact]
        public async Task TestManualChunkOperations_CanceledToken_DoNotInvokeLastRequestExecuting()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);
                int lastRequestCalls = 0;
                uploader.LastRequestExecuting += _ => lastRequestCalls++;

                using var cts = new System.Threading.CancellationTokenSource();
                cts.Cancel();
                using var finalChunk = new MemoryStream(new byte[100]);

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    uploader.UploadChunkAsync(finalChunk, isFinalChunk: true, rangeStart: 0, cancellationToken: cts.Token));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    uploader.FinalizeUploadAsync(100, cts.Token));

                Assert.Equal(0, lastRequestCalls);
            }
        }

        [Fact]
        public async Task TestUploadChunk_InvalidArguments_DoNotRaiseProgressOrMoveStream()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);
                var events = new List<IUploadProgress>();
                uploader.ProgressChanged += events.Add;

                using var unaligned = new MemoryStream(new byte[1000]);
                await Assert.ThrowsAsync<ArgumentException>(() => uploader.UploadChunkAsync(unaligned, isFinalChunk: false));

                Assert.Empty(events);
                Assert.Equal(0, unaligned.Position);
                Assert.Empty(server.ReceivedContentRanges);
            }
        }

        [Fact]
        public async Task TestManualChunkOperations_RelativeSessionUri_ThrowsClearError()
        {
            var relativeUri = new Uri("upload/storage/v1/b/bucket/o?uploadType=resumable&upload_id=secret", UriKind.Relative);
            var uploader = ResumableUpload.CreateFromUploadUri(relativeUri, Stream.Null);
            using var chunk = new MemoryStream(new byte[ResumableUpload.MinimumChunkSize]);

            var uploadEx = await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.UploadChunkAsync(chunk, isFinalChunk: false, rangeStart: 0));
            var finalizeEx = await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.FinalizeUploadAsync(100));
            var statusEx = await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.QueryUploadStatusAsync());

            foreach (var ex in new[] { uploadEx, finalizeEx, statusEx })
            {
                Assert.Contains("absolute", ex.Message);
                Assert.DoesNotContain("secret", ex.Message);
            }
            Assert.Equal(0, chunk.Position);
        }

        [Fact]
        public async Task TestQueryUploadStatus_AfterCompletion_DoesNotRefireResponseReceived()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var uploader = new TestResumableUploadWithResponse<object, ManualChunkObject>(
                    service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                int responseReceivedCount = 0;
                uploader.ResponseReceived += _ => responseReceivedCount++;
                await uploader.InitiateSessionAsync();

                using (var last = new MemoryStream(new byte[100]))
                {
                    Assert.Equal(UploadStatus.Completed, (await uploader.UploadChunkAsync(last, isFinalChunk: true, rangeStart: 0)).Status);
                }
                Assert.Equal(1, responseReceivedCount);

                var status1 = await uploader.QueryUploadStatusAsync();
                var status2 = await uploader.QueryUploadStatusAsync();

                Assert.Equal(UploadStatus.Completed, status1.Status);
                Assert.Equal(100, status2.BytesSent);
                Assert.Equal(1, responseReceivedCount);
                Assert.Equal("100", uploader.ResponseBody.Size);
            }
        }

        [Fact]
        public async Task TestManualChunkOperations_AfterUploadAsyncOnSameInstance_Throw()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                byte[] content = Encoding.UTF8.GetBytes("whole content");
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, new MemoryStream(content));
                Assert.Equal(UploadStatus.Completed, (await uploader.UploadAsync()).Status);
                int requestsAfterUpload = server.ReceivedContentRanges.Count;

                using var chunk = new MemoryStream(new byte[ResumableUpload.MinimumChunkSize]);
                await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.UploadChunkAsync(chunk, isFinalChunk: false, rangeStart: 0));
                await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.FinalizeUploadAsync(content.Length));
                await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.QueryUploadStatusAsync());

                Assert.Equal(requestsAfterUpload, server.ReceivedContentRanges.Count);
                Assert.Equal(UploadStatus.Completed, uploader.GetProgress().Status);
            }
        }

        [Fact]
        public async Task TestUploadChunk_TransientServerError_RetriesSameRangeAndContent()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var uploader = await CreateRetryingUploaderAsync(service);
                byte[] chunkData = CreatePatternedData(ResumableUpload.MinimumChunkSize);
                using var stream = new MemoryStream(chunkData);
                server.TransientErrorsRemaining = 1;

                var progress = await uploader.UploadChunkAsync(stream, isFinalChunk: false, rangeStart: 0);

                Assert.Equal(UploadStatus.Uploading, progress.Status);
                Assert.Null(progress.Exception);
                Assert.Equal(ResumableUpload.MinimumChunkSize, progress.BytesSent);
                // The retry re-sends the same range with the full content, rewound to the chunk start.
                Assert.Equal(new[] { "bytes 0-262143/*", "bytes 0-262143/*" }, server.ReceivedContentRanges);
                Assert.Equal(chunkData, server.ReceivedBytes);
                Assert.Equal(chunkData.Length, stream.Position);
            }
        }

        [Fact]
        public async Task TestUploadChunk_FinalChunk_TransientServerError_Completes()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var uploader = await CreateRetryingUploaderAsync(service);
                byte[] chunkData = CreatePatternedData(100);
                using var stream = new MemoryStream(chunkData);
                server.TransientErrorsRemaining = 1;

                var progress = await uploader.UploadChunkAsync(stream, isFinalChunk: true, totalKnownSize: 100, rangeStart: 0);

                Assert.Equal(UploadStatus.Completed, progress.Status);
                Assert.Equal(100, progress.BytesSent);
                Assert.Equal(new[] { "bytes 0-99/100", "bytes 0-99/100" }, server.ReceivedContentRanges);
                Assert.Equal(chunkData, server.ReceivedBytes);
            }
        }

        [Fact]
        public async Task TestUploadChunk_NonSeekableStream_TransientServerError_RetriesBufferedContent()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var uploader = await CreateRetryingUploaderAsync(service);
                byte[] chunkData = CreatePatternedData(ResumableUpload.MinimumChunkSize);
                var nonSeekableStream = new UnknownSizeMemoryStream(chunkData);
                server.TransientErrorsRemaining = 1;

                var progress = await uploader.UploadChunkAsync(nonSeekableStream, isFinalChunk: false, rangeStart: 0);

                Assert.Equal(UploadStatus.Uploading, progress.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize, progress.BytesSent);
                // The non-seekable stream was read once into a buffer; the retry is sent from that buffer.
                Assert.Equal(2, server.ReceivedContentRanges.Count);
                Assert.Equal(chunkData, server.ReceivedBytes);
            }
        }

        [Fact]
        public async Task TestQueryAndFinalize_TransientServerError_Retried()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var uploader = await CreateRetryingUploaderAsync(service);
                byte[] chunkData = CreatePatternedData(ResumableUpload.MinimumChunkSize);
                using var stream = new MemoryStream(chunkData);
                Assert.Equal(UploadStatus.Uploading, (await uploader.UploadChunkAsync(stream, isFinalChunk: false, rangeStart: 0)).Status);

                server.TransientErrorsRemaining = 1;
                var status = await uploader.QueryUploadStatusAsync();
                Assert.Equal(UploadStatus.Uploading, status.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize, status.BytesSent);

                server.TransientErrorsRemaining = 1;
                var finalStatus = await uploader.FinalizeUploadAsync(ResumableUpload.MinimumChunkSize);
                Assert.Equal(UploadStatus.Completed, finalStatus.Status);
                Assert.Equal(ResumableUpload.MinimumChunkSize, finalStatus.BytesSent);

                Assert.Equal(
                    new[] { "bytes 0-262143/*", "bytes */*", "bytes */*", "bytes */262144", "bytes */262144" },
                    server.ReceivedContentRanges);
            }
        }

        [Fact]
        public async Task TestUploadChunk_TransientServerError_WithoutRetryingClient_ReturnsFailed()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                // No HttpClient option: the default client has no back-off handler, so a 503 is not retried.
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);
                using var stream = new MemoryStream(CreatePatternedData(ResumableUpload.MinimumChunkSize));
                server.TransientErrorsRemaining = 1;

                var progress = await uploader.UploadChunkAsync(stream, isFinalChunk: false, rangeStart: 0);

                Assert.Equal(UploadStatus.Failed, progress.Status);
                var ex = Assert.IsType<GoogleApiException>(progress.Exception);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.HttpStatusCode);
                Assert.Single(server.ReceivedContentRanges);
                Assert.Empty(server.ReceivedBytes);
            }
        }

        [Fact]
        public async Task TestUploadChunk_NonSeekableStreamLongerThanChunkSize_ThrowsWithoutSending()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);
                uploader.ChunkSize = ResumableUpload.MinimumChunkSize;
                var nonSeekableStream = new UnknownSizeMemoryStream(new byte[ResumableUpload.MinimumChunkSize + 1]);

                var ex = await Assert.ThrowsAsync<ArgumentException>(() => uploader.UploadChunkAsync(nonSeekableStream, isFinalChunk: true, rangeStart: 0));

                Assert.Contains("ChunkSize", ex.Message);
                Assert.Empty(server.ReceivedContentRanges);
            }
        }

        [Fact]
        public async Task TestUploadChunk_RangeStartOverflow_ThrowsWithoutSending()
        {
            using (var server = new ManualChunkServer(_server))
            using (var service = new MockClientService(server.HttpPrefix))
            {
                var tmpUploader = new TestResumableUpload(service, "ManualChunk", "POST", Stream.Null, "text/plain", 100);
                var sessionUri = await tmpUploader.InitiateSessionAsync();
                var uploader = ResumableUpload.CreateFromUploadUri(sessionUri, Stream.Null);
                using var chunk = new MemoryStream(new byte[ResumableUpload.MinimumChunkSize]);

                var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                    uploader.UploadChunkAsync(chunk, isFinalChunk: false, rangeStart: long.MaxValue - 10));

                Assert.Equal("rangeStart", ex.ParamName);
                Assert.Empty(server.ReceivedContentRanges);
                Assert.Equal(0, chunk.Position);
            }
        }
    }
}
