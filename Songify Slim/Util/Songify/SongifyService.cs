using Songify_Slim.Models;
using Songify_Slim.Util.General;
using Songify_Slim.Util.Songify.APIs;
using Swan.Formatters;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Songify_Slim.Util.Configuration;

namespace Songify_Slim.Util.Songify
{
    internal class SongifyService
    {
        // One song request at a time, so a running upload can't overwrite ClearUploadedDataAsync.
        private static readonly SemaphoreSlim SongGate = new(1, 1);

        public static async Task UploadSong(SongUploadPayload payload)
        {
            if (!Settings.Upload)
                return;

            await SongGate.WaitAsync();
            try
            {
                if (Settings.Upload)
                    await SongifyApi.PostSongAsync(Json.Serialize(payload));
            }
            catch (Exception e)
            {
                Logger.Error(LogSource.Api, "Error uploading Song information", e);
            }
            finally
            {
                SongGate.Release();
            }
        }

        /// <summary>
        /// Blanks the current song and clears the open request queue on the Songify server.
        /// Works while uploads are off, because it only removes data.
        /// </summary>
        public static async Task ClearUploadedDataAsync()
        {
            await SongGate.WaitAsync();
            try
            {
                await SongifyApi.PostSongAsync(Json.Serialize(SongFetcher.BuildSongUploadPayload(
                    "", "", "", "", "", "", Enums.RequestPlayerType.Other, null)));
                await SongifyApi.ClearQueueAsync(Json.Serialize(new { uuid = Settings.Uuid }));
            }
            catch (Exception e)
            {
                Logger.Error(LogSource.Api, "Error clearing uploaded song information", e);
            }
            finally
            {
                SongGate.Release();
            }
        }
    }
}