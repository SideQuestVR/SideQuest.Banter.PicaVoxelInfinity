
## Persistence and the edit lock

A chunk saves *all* of its edits over the record stored for it, so a chunk that hasn't got the stored record must not
be edited: its save would erase what others built. A persister that sets `TracksLoads` reports each load
(`Chunk.CompletePersistedLoad` / `FailPersistedLoad`) and chunks refuse local edits (`Chunk.IsEditable`,
`Chunk.LoadState`: Pending, Failed, Loaded) until the record is in. `VoxelManipulator.OnManipulatorEditBlocked` and the
`OnVoxelManipulatorEditBlocked` event say when an edit was refused. Edits other players make meanwhile are shown at once
and put back after the stored edits are applied.

`BanterPersister` retries failed loads and saves (backing off between `RetryDelayMin` and `RetryDelayMax`), sends one
save per chunk at a time with the newest data last, and keeps batch URLs under `MaxBatchUrlLength`. Edits still inside
the persist interval are saved when the app pauses or quits.
