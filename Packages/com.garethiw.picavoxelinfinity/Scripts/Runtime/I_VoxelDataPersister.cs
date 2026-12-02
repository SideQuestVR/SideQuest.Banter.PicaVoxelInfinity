using UnityEngine;

namespace PicaVoxel
{
    public interface I_VoxelDataPersister
    {
        public bool IsReady { get; }

        /// <summary>
        /// True when the persister answers every <see cref="LoadChunk"/> by calling Chunk.CompletePersistedLoad once it has
        /// really got the saved edits (or knows there are none), and Chunk.FailPersistedLoad when it couldn't, retrying
        /// until it can. Chunks then refuse edits until that answer is in, so that an edit made without the saved ones
        /// can't be saved over them.
        /// </summary>
        public bool TracksLoads => false;
        
        public bool SaveChunk(Volume vol, int x, int y, int z, byte[] data);
        public bool LoadChunk(Volume vol, int x, int y, int z);
    }
}