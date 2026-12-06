using ES.Proto.Engine;
using Fe.Core;
using FPC = Fe.Proto.Clients;
using Grpc.Core;
using System;
using System.Threading.Tasks;

namespace ES.Engine.Service
{
    /// <summary>
    /// The file browser's RPC surface.
    ///
    /// The rules live in <see cref="EngineBrowser"/> and are shared with nothing else; this file does the
    /// transport work and turns a refusal into the engine's own words, which the console shows as-is. A
    /// refusal is not an error condition here — it is the answer, and it says why.
    /// </summary>
    public partial class ESEngineImpl
    {
        /// <summary>
        /// One directory inside the roots, for a client to draw.
        /// </summary>
        public override Task<FileListReply> ListDirectory(FileListRequest request, ServerCallContext context)
        {
            try
            {
                if (!EngineBrowser.ListDirectory(request.Path, request.Maxentries, out FileListReply reply, out string error))
                    return Task.FromResult(Refuse__FileList(error));

                reply.Status = new FPC.Status() { Success = true };

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to list a directory for the file browser", exc);

                return Task.FromResult(Refuse__FileList($"Failed to list that directory: {exc.Message}"));
            }
        }

        /// <summary>
        /// One file inside the roots, to hand to a browser.
        /// </summary>
        public override Task<FileDownloadReply> DownloadFile(FileRequest request, ServerCallContext context)
        {
            try
            {
                if (!EngineBrowser.Download(request.Path, out byte[] content, out string name, out string error))
                    return Task.FromResult(Refuse__FileDownload(error));

                return Task.FromResult(new FileDownloadReply()
                {
                    Status = new FPC.Status() { Success = true },
                    Name = name,
                    Content = Google.Protobuf.ByteString.CopyFrom(content),
                    Size = content.Length
                });
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to read a file for the file browser", exc);

                return Task.FromResult(Refuse__FileDownload($"Failed to read that file: {exc.Message}"));
            }
        }

        /// <summary>
        /// Write a file into the roots.
        /// </summary>
        public override Task<FileOperationReply> UploadFile(FileUploadRequest request, ServerCallContext context)
        {
            try
            {
                byte[] content = request.Content == null ? Array.Empty<byte>() : request.Content.ToByteArray();

                if (!EngineBrowser.Upload(request.Path, content, request.Overwrite, out string message, out string error))
                    return Task.FromResult(Refuse__FileOperation(error));

                return Task.FromResult(new FileOperationReply()
                {
                    Status = new FPC.Status() { Success = true },
                    Message = message
                });
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to write an uploaded file", exc);

                return Task.FromResult(Refuse__FileOperation($"Failed to write that file: {exc.Message}"));
            }
        }

        /// <summary>
        /// Move a file inside the roots to the trash.
        /// </summary>
        public override Task<FileOperationReply> DeleteFile(FileRequest request, ServerCallContext context)
        {
            try
            {
                if (!EngineBrowser.Delete(request.Path, out string message, out string error))
                    return Task.FromResult(Refuse__FileOperation(error));

                Logging.Info($"File browser: moved [{request.Path}] to the trash ({message})");

                return Task.FromResult(new FileOperationReply()
                {
                    Status = new FPC.Status() { Success = true },
                    Message = message
                });
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to move a file to the trash", exc);

                return Task.FromResult(Refuse__FileOperation($"Failed to delete that file: {exc.Message}"));
            }
        }

        static FileListReply Refuse__FileList(string reason) => new FileListReply()
        {
            Status = new FPC.Status()
            {
                Success = false,
                Messages = { reason }
            }
        };

        static FileDownloadReply Refuse__FileDownload(string reason) => new FileDownloadReply()
        {
            Status = new FPC.Status()
            {
                Success = false,
                Messages = { reason }
            }
        };

        static FileOperationReply Refuse__FileOperation(string reason) => new FileOperationReply()
        {
            Status = new FPC.Status()
            {
                Success = false,
                Messages = { reason }
            }
        };
    }
}
