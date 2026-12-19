using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Glacier.Graph.Storage
{
    /// <summary>
    /// A Compressed Sparse Row (CSR) graph store supporting high-throughput direct Memory-Mapped File (MMF)
    /// pointer traversal for instant zero-lock graph queries, alongside an optional software LRU page cache
    /// for strictly memory-constrained environments.
    /// </summary>
    public unsafe class CsrGraphStore : IDisposable
    {
        private readonly Dictionary<string, int> _externalToInternalId = new();
        private readonly Dictionary<int, string> _internalToExternalId = new();
        private readonly Dictionary<string, int> _relationTypes = new();
        private readonly Dictionary<int, string> _relationTypeNames = new();
        private readonly string[] _nodeMetadata;

        public int NodeCount { get; private set; }
        public int EdgeCount { get; private set; }
        public bool IsSorted { get; private set; }
        public bool IsMemoryMapped => _basePointer != null;
        public static bool IsOsPagePrefetchSupported => OsPagePrefetch.IsSupported;
        internal bool HasEdgeWeights => _edgeWeightsStart >= 0;

        private readonly FileStream _fs;
        private readonly long _fileLength;
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _accessor;
        private byte* _basePointer;
        private int _disposed;
        private int _activeMmfReaders;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnterMmfAccess()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(CsrGraphStore));
            Interlocked.Increment(ref _activeMmfReaders);
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Decrement(ref _activeMmfReaders);
                throw new ObjectDisposedException(nameof(CsrGraphStore));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExitMmfAccess()
        {
            Interlocked.Decrement(ref _activeMmfReaders);
        }

        internal readonly long _rowOffsetsStart;
        internal readonly long _columnIndicesStart;
        internal readonly long _edgeRelationsStart;
        internal readonly long _edgeWeightsStart;

        private readonly object _lock = new();

        // Software page cache to enforce strict memory limit (e.g. 256KB) when MMF is disabled
        private readonly int _pageSize = 4096;
        private readonly byte[][] _pages;
        private readonly long[] _pageTags;
        private readonly long[] _pageAccess;
        private long _accessCounter = 0;

        public CsrGraphStore(string filePath, int maxMemoryBytes = 256 * 1024, bool useMemoryMapping = true)
            : this(filePath, maxMemoryBytes, useMemoryMapping, prefetchOnOpen: false)
        {
        }

        public CsrGraphStore(string filePath, int maxMemoryBytes, bool useMemoryMapping, bool prefetchOnOpen)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxMemoryBytes, 0);

            _fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);

            try
            {
                _fileLength = _fs.Length;
                int version;

                try
                {
                    using var reader = new BinaryReader(_fs, Encoding.UTF8, leaveOpen: true);

                    if (reader.ReadString() != "GCSR")
                    {
                        throw new InvalidDataException("Invalid CSR Graph file format.");
                    }

                    version = reader.ReadInt32();
                    if (version < 1 || version > CsrGraphCompiler.CurrentVersion)
                    {
                        throw new InvalidDataException($"Unsupported CSR Graph format version: {version}.");
                    }

                    NodeCount = reader.ReadInt32();
                    EdgeCount = reader.ReadInt32();
                    if (NodeCount < 0 || EdgeCount < 0 || NodeCount > int.MaxValue - 2)
                    {
                        throw new InvalidDataException("Corrupt CSR Graph header: invalid node or edge count.");
                    }

                    long minArrayBytes = checked(((long)NodeCount + 2L) * sizeof(int) + (long)EdgeCount * (version >= 2 ? 12L : 8L));
                    if (minArrayBytes > _fileLength - _fs.Position)
                    {
                        throw new InvalidDataException(
                            $"Truncated or corrupt CSR Graph header: arrays require at least {minArrayBytes} bytes, remaining {_fileLength - _fs.Position}.");
                    }

                    if (version >= 3)
                    {
                        int flags = reader.ReadInt32();
                        IsSorted = (flags & CsrGraphCompiler.FlagNeighborsSorted) != 0;
                    }
                    else
                    {
                        IsSorted = false;
                    }

                    // Read Relation Types
                    int relCount = reader.ReadInt32();
                    if (relCount < 0)
                    {
                        throw new InvalidDataException("Corrupt CSR Graph header: negative relation count.");
                    }

                    for (int i = 0; i < relCount; i++)
                    {
                        string relName = reader.ReadString();
                        int relId = reader.ReadInt32();
                        _relationTypes[relName] = relId;
                        _relationTypeNames[relId] = relName;
                    }

                    // Read Node ID Mappings
                    int idCount = reader.ReadInt32();
                    if (idCount < 0 || idCount > NodeCount)
                    {
                        throw new InvalidDataException(
                            $"Corrupt CSR Graph header: node ID count {idCount} is out of bounds for NodeCount={NodeCount}.");
                    }

                    for (int i = 0; i < idCount; i++)
                    {
                        string key = reader.ReadString();
                        int val = reader.ReadInt32();
                        if (val < 1 || val > NodeCount)
                        {
                            throw new InvalidDataException(
                                $"Corrupt CSR Graph header: internal node ID {val} is out of bounds [1..{NodeCount}].");
                        }

                        if (!_externalToInternalId.TryAdd(key, val) || !_internalToExternalId.TryAdd(val, key))
                        {
                            throw new InvalidDataException(
                                $"Corrupt CSR Graph header: duplicate node ID mapping '{key}' -> {val}.");
                        }
                    }

                    // Read String Metadata (only retain active slots 0..NodeCount)
                    int serializedMetadataSlots = reader.ReadInt32();
                    if (serializedMetadataSlots < 0 || serializedMetadataSlots > _fileLength - _fs.Position)
                    {
                        throw new InvalidDataException("Corrupt CSR Graph header: invalid metadata slot count.");
                    }

                    _nodeMetadata = new string[NodeCount + 1];
                    Array.Fill(_nodeMetadata, string.Empty);

                    for (int i = 0; i < serializedMetadataSlots; i++)
                    {
                        string meta = reader.ReadString();
                        if (i <= NodeCount)
                        {
                            _nodeMetadata[i] = meta;
                        }
                    }
                }
                catch (EndOfStreamException ex)
                {
                    throw new InvalidDataException("Truncated CSR Graph file header.", ex);
                }

                _rowOffsetsStart = _fs.Position;
                _columnIndicesStart = checked(_rowOffsetsStart + ((long)NodeCount + 2L) * sizeof(int));
                _edgeRelationsStart = checked(_columnIndicesStart + (long)EdgeCount * sizeof(int));
                _edgeWeightsStart = version >= 2
                    ? checked(_edgeRelationsStart + (long)EdgeCount * sizeof(int))
                    : -1L;

                long requiredLength = version >= 2
                    ? checked(_edgeWeightsStart + (long)EdgeCount * sizeof(float))
                    : checked(_edgeRelationsStart + (long)EdgeCount * sizeof(int));

                if (_fileLength < requiredLength)
                {
                    throw new InvalidDataException(
                        $"Truncated or corrupt CSR Graph file: expected at least {requiredLength} bytes, but file is {_fileLength} bytes.");
                }

                if (useMemoryMapping)
                {
                    try
                    {
                        _mmf = MemoryMappedFile.CreateFromFile(_fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
                        _accessor = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                        _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref _basePointer);
                    }
                    catch
                    {
                        _basePointer = null;
                    }
                }

                // Allocate Software LRU Page Cache only when MMF is disabled or unavailable
                if (_basePointer == null)
                {
                    int numPages = Math.Max(1, maxMemoryBytes / _pageSize);
                    _pages = new byte[numPages][];
                    for (int i = 0; i < numPages; i++)
                    {
                        _pages[i] = new byte[_pageSize];
                    }
                    _pageTags = new long[numPages];
                    Array.Fill(_pageTags, -1L);
                    _pageAccess = new long[numPages];
                }
                else
                {
                    _pages = Array.Empty<byte[]>();
                    _pageTags = Array.Empty<long>();
                    _pageAccess = Array.Empty<long>();
                }

                if (prefetchOnOpen && _basePointer != null)
                {
                    PrefetchAll(includeWeights: HasEdgeWeights);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal ReadOnlySpan<byte> GetPage(long offset)
        {
            long pageIndex = offset / _pageSize;
            int cacheSlot = -1;
            int lruSlot = 0;
            long minAccess = long.MaxValue;

            for (int i = 0; i < _pageTags.Length; i++)
            {
                if (_pageTags[i] == pageIndex)
                {
                    cacheSlot = i;
                    break;
                }
                if (_pageAccess[i] < minAccess)
                {
                    minAccess = _pageAccess[i];
                    lruSlot = i;
                }
            }

            if (cacheSlot == -1)
            {
                // Cache miss: evict LRU slot and load new page from disk
                cacheSlot = lruSlot;
                _pageTags[cacheSlot] = pageIndex;
                long fileOffset = pageIndex * _pageSize;

                long remainingBytes = _fileLength - fileOffset;
                int bytesToRead = remainingBytes > 0 ? (int)Math.Min(_pageSize, remainingBytes) : 0;

                int totalRead = 0;
                while (totalRead < bytesToRead)
                {
                    int read = RandomAccess.Read(
                        _fs.SafeFileHandle,
                        _pages[cacheSlot].AsSpan(totalRead, bytesToRead - totalRead),
                        fileOffset + totalRead);
                    if (read == 0) break;
                    totalRead += read;
                }

                // Clear stale tail bytes when reading a partial EOF page
                if (totalRead < _pageSize)
                {
                    _pages[cacheSlot].AsSpan(totalRead, _pageSize - totalRead).Clear();
                }
            }

            _pageAccess[cacheSlot] = ++_accessCounter;
            return _pages[cacheSlot];
        }

        internal int ReadInt32(long offset)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (offset < 0 || offset + sizeof(int) > _fileLength)
            {
                throw new InvalidDataException($"CSR read offset {offset} is out of file bounds ({_fileLength}).");
            }

            if (_basePointer != null)
            {
                return *(int*)(_basePointer + offset);
            }

            lock (_lock)
            {
                var span = GetPage(offset);
                int inPageOffset = (int)(offset % _pageSize);

                // Handle 32-bit values that straddle a 4KB page boundary
                if (inPageOffset > _pageSize - sizeof(int))
                {
                    Span<byte> temp = stackalloc byte[sizeof(int)];
                    int firstPart = _pageSize - inPageOffset;
                    span.Slice(inPageOffset, firstPart).CopyTo(temp);
                    var span2 = GetPage(offset + firstPart);
                    span2.Slice(0, sizeof(int) - firstPart).CopyTo(temp.Slice(firstPart));
                    return MemoryMarshal.Read<int>(temp);
                }

                return MemoryMarshal.Read<int>(span.Slice(inPageOffset));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float ReadSingle(long offset)
        {
            return BitConverter.Int32BitsToSingle(ReadInt32(offset));
        }

        public int GetExternalToInternalId(string externalId)
        {
            ArgumentNullException.ThrowIfNull(externalId);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _externalToInternalId.TryGetValue(externalId, out int val) ? val : 0;
        }

        public bool TryGetInternalId(string externalId, out int internalId)
        {
            ArgumentNullException.ThrowIfNull(externalId);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _externalToInternalId.TryGetValue(externalId, out internalId);
        }

        public string GetExternalId(int internalId)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _internalToExternalId.TryGetValue(internalId, out string? val) && val != null ? val : string.Empty;
        }

        public string GetNodeMetadata(string externalId)
        {
            ArgumentNullException.ThrowIfNull(externalId);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _externalToInternalId.TryGetValue(externalId, out int id)
                ? GetNodeMetadataByInternalId(id)
                : string.Empty;
        }

        public string GetNodeMetadataByInternalId(int internalId)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (internalId <= 0 || internalId > NodeCount || internalId >= _nodeMetadata.Length)
            {
                return string.Empty;
            }
            return _nodeMetadata[internalId] ?? string.Empty;
        }

        public string GetRelationType(int relationId)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _relationTypeNames.TryGetValue(relationId, out string? name) && name != null ? name : string.Empty;
        }

        public int GetRelationId(string relationType)
        {
            ArgumentNullException.ThrowIfNull(relationType);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _relationTypes.TryGetValue(relationType, out int id) ? id : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ValidateEdgeSliceBounds(int startIdx, int endIdx)
        {
            if (startIdx < 0 || endIdx < startIdx || endIdx > EdgeCount)
            {
                throw new InvalidDataException($"Corrupt CSR row offsets [{startIdx}..{endIdx}) for EdgeCount={EdgeCount}.");
            }
        }

        public bool TryGetNeighbors(int internalId, out ReadOnlySpan<int> neighbors)
        {
            EnterMmfAccess();
            try
            {
                if (_basePointer != null && internalId > 0 && internalId <= NodeCount)
                {
                    int* pRowOffsets = (int*)(_basePointer + _rowOffsetsStart);
                    int startIdx = pRowOffsets[internalId];
                    int endIdx = pRowOffsets[internalId + 1];
                    ValidateEdgeSliceBounds(startIdx, endIdx);

                    neighbors = new ReadOnlySpan<int>((int*)(_basePointer + _columnIndicesStart) + startIdx, endIdx - startIdx);
                    return true;
                }

                neighbors = default;
                return false;
            }
            finally
            {
                ExitMmfAccess();
            }
        }

        public bool TryGetNeighborsAndWeights(int internalId, out ReadOnlySpan<int> neighbors, out ReadOnlySpan<float> weights)
        {
            EnterMmfAccess();
            try
            {
                if (_basePointer != null && _edgeWeightsStart >= 0 && internalId > 0 && internalId <= NodeCount)
                {
                    int* pRowOffsets = (int*)(_basePointer + _rowOffsetsStart);
                    int startIdx = pRowOffsets[internalId];
                    int endIdx = pRowOffsets[internalId + 1];
                    ValidateEdgeSliceBounds(startIdx, endIdx);

                    int count = endIdx - startIdx;
                    neighbors = new ReadOnlySpan<int>((int*)(_basePointer + _columnIndicesStart) + startIdx, count);
                    weights = new ReadOnlySpan<float>((float*)(_basePointer + _edgeWeightsStart) + startIdx, count);
                    return true;
                }

                neighbors = default;
                weights = default;
                return false;
            }
            finally
            {
                ExitMmfAccess();
            }
        }

        public ReadOnlySpan<int> GetRowOffsetsSpan()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_basePointer != null)
            {
                return new ReadOnlySpan<int>((int*)(_basePointer + _rowOffsetsStart), NodeCount + 2);
            }
            return default;
        }

        public ReadOnlySpan<int> GetColumnIndicesSpan()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_basePointer != null)
            {
                return new ReadOnlySpan<int>((int*)(_basePointer + _columnIndicesStart), EdgeCount);
            }
            return default;
        }

        public ReadOnlySpan<int> GetEdgeRelationsSpan()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_basePointer != null)
            {
                return new ReadOnlySpan<int>((int*)(_basePointer + _edgeRelationsStart), EdgeCount);
            }
            return default;
        }

        public ReadOnlySpan<float> GetEdgeWeightsSpan()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_basePointer != null && _edgeWeightsStart >= 0)
            {
                return new ReadOnlySpan<float>((float*)(_basePointer + _edgeWeightsStart), EdgeCount);
            }
            return default;
        }

        public int GetNodeDegree(int internalId)
        {
            EnterMmfAccess();
            try
            {
                if (internalId <= 0 || internalId > NodeCount) return 0;

                if (_basePointer != null)
                {
                    int* pRowOffsets = (int*)(_basePointer + _rowOffsetsStart);
                    int startIdx = pRowOffsets[internalId];
                    int endIdx = pRowOffsets[internalId + 1];
                    ValidateEdgeSliceBounds(startIdx, endIdx);
                    return endIdx - startIdx;
                }

                long rowOffsetPos = _rowOffsetsStart + (long)internalId * sizeof(int);
                int s = ReadInt32(rowOffsetPos);
                int e = ReadInt32(rowOffsetPos + sizeof(int));
                ValidateEdgeSliceBounds(s, e);
                return e - s;
            }
            finally
            {
                ExitMmfAccess();
            }
        }

        public bool ContainsNeighbor(int internalId, int targetNeighborId)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (internalId <= 0 || internalId > NodeCount) return false;

            if (TryGetNeighbors(internalId, out var neighbors))
            {
                return Kernels.CsrKernels.ContainsNeighbor(neighbors, targetNeighborId);
            }

            var edges = GetOutwardEdgesByInternalId(internalId);
            while (edges.MoveNext())
            {
                if (edges.CurrentTargetNodeId == targetNeighborId) return true;
                edges.Advance();
            }
            return false;
        }

        public void ComputeDegrees(int startNode, Span<int> destination)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (destination.Length == 0) return;

            ArgumentOutOfRangeException.ThrowIfLessThan(startNode, 0);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(startNode + destination.Length, NodeCount + 1);

            if (_basePointer != null)
            {
                var rowOffsets = GetRowOffsetsSpan();
                Kernels.CsrKernels.ComputeDegrees(rowOffsets, startNode, destination);
            }
            else
            {
                for (int i = 0; i < destination.Length; i++)
                {
                    int nodeIdx = startNode + i;
                    long rowOffsetPos = _rowOffsetsStart + (long)nodeIdx * sizeof(int);
                    int s = ReadInt32(rowOffsetPos);
                    int e = ReadInt32(rowOffsetPos + sizeof(int));
                    destination[i] = e - s;
                }
            }
        }

        public int CountCommonNeighbors(int nodeA, int nodeB, bool isSorted = false)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (nodeA <= 0 || nodeA > NodeCount || nodeB <= 0 || nodeB > NodeCount)
            {
                return 0;
            }

            if (TryGetNeighbors(nodeA, out var neighborsA) && TryGetNeighbors(nodeB, out var neighborsB))
            {
                return Kernels.CsrKernels.CountCommonNeighbors(neighborsA, neighborsB, IsSorted);
            }

            if (IsSorted)
            {
                int sortedCount = 0;
                var edgesA = GetOutwardEdgesByInternalId(nodeA);
                var edgesB = GetOutwardEdgesByInternalId(nodeB);
                bool hasA = edgesA.MoveNext();
                bool hasB = edgesB.MoveNext();

                while (hasA && hasB)
                {
                    int valA = edgesA.CurrentTargetNodeId;
                    int valB = edgesB.CurrentTargetNodeId;

                    if (valA == valB)
                    {
                        sortedCount++;
                        edgesA.Advance();
                        edgesB.Advance();
                        hasA = edgesA.MoveNext();
                        hasB = edgesB.MoveNext();
                    }
                    else if (valA < valB)
                    {
                        edgesA.Advance();
                        hasA = edgesA.MoveNext();
                    }
                    else
                    {
                        edgesB.Advance();
                        hasB = edgesB.MoveNext();
                    }
                }

                return sortedCount;
            }

            int count = 0;
            var edgesUnsortedA = GetOutwardEdgesByInternalId(nodeA);
            while (edgesUnsortedA.MoveNext())
            {
                int neighbor = edgesUnsortedA.CurrentTargetNodeId;
                if (ContainsNeighbor(nodeB, neighbor)) count++;
                edgesUnsortedA.Advance();
            }
            return count;
        }

        public CsrEdgeEnumerator GetOutwardEdges(string externalId)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            int internalId = GetExternalToInternalId(externalId);
            return GetOutwardEdgesByInternalId(internalId);
        }

        public CsrEdgeEnumerator GetOutwardEdgesByInternalId(int internalId)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (internalId <= 0 || internalId > NodeCount)
            {
                return default;
            }

            if (_basePointer != null)
            {
                int* pRowOffsets = (int*)(_basePointer + _rowOffsetsStart);
                int startIdx = pRowOffsets[internalId];
                int endIdx = pRowOffsets[internalId + 1];
                ValidateEdgeSliceBounds(startIdx, endIdx);
                return new CsrEdgeEnumerator(this, startIdx, endIdx);
            }

            long rowOffsetPos = _rowOffsetsStart + (long)internalId * sizeof(int);
            int s = ReadInt32(rowOffsetPos);
            int e = ReadInt32(rowOffsetPos + sizeof(int));
            ValidateEdgeSliceBounds(s, e);
            return new CsrEdgeEnumerator(this, s, e);
        }

        /// <summary>
        /// Issues an OS lookahead virtual-memory page prefetch (<c>PrefetchVirtualMemory</c> on Windows /
        /// <c>madvise(MADV_WILLNEED)</c> on Linux) for the CSR row-offsets and column-indices sections.
        /// </summary>
        public void PrefetchTopology()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_basePointer == null) return;
            long len = _edgeRelationsStart - _rowOffsetsStart;
            if (len > 0)
            {
                PrefetchFileRange(_rowOffsetsStart, len);
            }
        }

        /// <summary>
        /// Issues an OS lookahead virtual-memory page prefetch for the CSR edge-weights section (if present).
        /// </summary>
        public void PrefetchWeights()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_basePointer == null || _edgeWeightsStart < 0) return;
            long len = _fileLength - _edgeWeightsStart;
            if (len > 0)
            {
                PrefetchFileRange(_edgeWeightsStart, len);
            }
        }

        /// <summary>
        /// Issues a single-syscall OS lookahead virtual-memory page prefetch for the memory-mapped CSR payload
        /// (<c>PrefetchVirtualMemory</c> on Windows / <c>madvise(MADV_WILLNEED)</c> on Linux).
        /// </summary>
        public void PrefetchAll(bool includeWeights = true)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_basePointer == null) return;

            if (includeWeights)
            {
                long len = _fileLength - _rowOffsetsStart;
                if (len > 0) PrefetchFileRange(_rowOffsetsStart, len);
            }
            else
            {
                PrefetchTopology();
            }
        }

        /// <summary>
        /// Issues an OS lookahead virtual-memory page prefetch (<c>PrefetchVirtualMemory</c> on Windows /
        /// <c>madvise(MADV_WILLNEED)</c> on Linux) for a byte range of the memory-mapped CSR file.
        /// </summary>
        public void PrefetchFileRange(long offset, long byteLength)
        {
            EnterMmfAccess();
            try
            {
                if (_basePointer == null || byteLength <= 0 || offset >= _fileLength) return;

                long clampedOffset = Math.Max(0L, offset);
                long clampedLen = Math.Min(byteLength, _fileLength - clampedOffset);
                if (clampedLen > 0)
                {
                    OsPagePrefetch.PrefetchRange(_basePointer + clampedOffset, (ulong)clampedLen);
                }
            }
            finally
            {
                ExitMmfAccess();
            }
        }

        /// <summary>
        /// Issues an OS lookahead virtual-memory page prefetch for a single node's CSR adjacency slice
        /// (and edge weights when <paramref name="includeWeights"/> is true).
        /// </summary>
        public void PrefetchNode(int internalId, bool includeWeights = false)
        {
            EnterMmfAccess();
            try
            {
                if (_basePointer == null || internalId <= 0 || internalId > NodeCount) return;

                int* pRowOffsets = (int*)(_basePointer + _rowOffsetsStart);
                int startIdx = pRowOffsets[internalId];
                int endIdx = pRowOffsets[internalId + 1];
                if (startIdx < 0 || endIdx <= startIdx || endIdx > EdgeCount) return;

                long edgeCount = endIdx - startIdx;
                if (includeWeights && _edgeWeightsStart >= 0)
                {
                    OsPagePrefetch.Win32MemoryRangeEntry* entries = stackalloc OsPagePrefetch.Win32MemoryRangeEntry[2];
                    entries[0] = new OsPagePrefetch.Win32MemoryRangeEntry
                    {
                        VirtualAddress = (IntPtr)(_basePointer + _columnIndicesStart + (long)startIdx * sizeof(int)),
                        NumberOfBytes = (nuint)(edgeCount * sizeof(int))
                    };
                    entries[1] = new OsPagePrefetch.Win32MemoryRangeEntry
                    {
                        VirtualAddress = (IntPtr)(_basePointer + _edgeWeightsStart + (long)startIdx * sizeof(float)),
                        NumberOfBytes = (nuint)(edgeCount * sizeof(float))
                    };
                    OsPagePrefetch.PrefetchRanges(entries, 2);
                }
                else
                {
                    OsPagePrefetch.PrefetchRange(
                        _basePointer + _columnIndicesStart + (long)startIdx * sizeof(int),
                        (ulong)(edgeCount * sizeof(int)));
                }
            }
            finally
            {
                ExitMmfAccess();
            }
        }

        /// <summary>
        /// Batches OS lookahead virtual-memory page prefetching across a frontier of node IDs in a minimal number of syscalls.
        /// </summary>
        public void PrefetchNodes(ReadOnlySpan<int> internalIds, bool includeWeights = false)
        {
            EnterMmfAccess();
            try
            {
                if (_basePointer == null || internalIds.IsEmpty || !OsPagePrefetch.IsSupported) return;

                const int MaxBatchEntries = 64;
                OsPagePrefetch.Win32MemoryRangeEntry* entries = stackalloc OsPagePrefetch.Win32MemoryRangeEntry[MaxBatchEntries];
                int entryCount = 0;
                int* pRowOffsets = (int*)(_basePointer + _rowOffsetsStart);
                bool withWeights = includeWeights && _edgeWeightsStart >= 0;

                for (int i = 0; i < internalIds.Length; i++)
                {
                    int id = internalIds[i];
                    if (id <= 0 || id > NodeCount) continue;

                    int startIdx = pRowOffsets[id];
                    int endIdx = pRowOffsets[id + 1];
                    if (startIdx < 0 || endIdx <= startIdx || endIdx > EdgeCount) continue;

                    long bytes = (long)(endIdx - startIdx) * sizeof(int);
                    int needed = withWeights ? 2 : 1;
                    if (entryCount + needed > MaxBatchEntries)
                    {
                        OsPagePrefetch.PrefetchRanges(entries, entryCount);
                        entryCount = 0;
                    }

                    entries[entryCount++] = new OsPagePrefetch.Win32MemoryRangeEntry
                    {
                        VirtualAddress = (IntPtr)(_basePointer + _columnIndicesStart + (long)startIdx * sizeof(int)),
                        NumberOfBytes = (nuint)bytes
                    };

                    if (withWeights)
                    {
                        entries[entryCount++] = new OsPagePrefetch.Win32MemoryRangeEntry
                        {
                            VirtualAddress = (IntPtr)(_basePointer + _edgeWeightsStart + (long)startIdx * sizeof(float)),
                            NumberOfBytes = (nuint)((long)(endIdx - startIdx) * sizeof(float))
                        };
                    }
                }

                if (entryCount > 0)
                {
                    OsPagePrefetch.PrefetchRanges(entries, entryCount);
                }
            }
            finally
            {
                ExitMmfAccess();
            }
        }

        /// <summary>
        /// Batches OS lookahead virtual-memory page prefetching for the row-offset entries of upcoming frontier nodes.
        /// </summary>
        internal void PrefetchRowOffsets(ReadOnlySpan<int> internalIds)
        {
            EnterMmfAccess();
            try
            {
                if (_basePointer == null || internalIds.IsEmpty || !OsPagePrefetch.IsSupported) return;

                const int MaxBatchEntries = 64;
                OsPagePrefetch.Win32MemoryRangeEntry* entries = stackalloc OsPagePrefetch.Win32MemoryRangeEntry[MaxBatchEntries];
                int entryCount = 0;
                byte* rowBase = _basePointer + _rowOffsetsStart;

                for (int i = 0; i < internalIds.Length; i++)
                {
                    int id = internalIds[i];
                    if (id <= 0 || id > NodeCount) continue;

                    if (entryCount == MaxBatchEntries)
                    {
                        OsPagePrefetch.PrefetchRanges(entries, entryCount);
                        entryCount = 0;
                    }

                    entries[entryCount++] = new OsPagePrefetch.Win32MemoryRangeEntry
                    {
                        VirtualAddress = (IntPtr)(rowBase + (long)id * sizeof(int)),
                        NumberOfBytes = 2 * sizeof(int)
                    };
                }

                if (entryCount > 0)
                {
                    OsPagePrefetch.PrefetchRanges(entries, entryCount);
                }
            }
            finally
            {
                ExitMmfAccess();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            var spin = new System.Threading.SpinWait();
            while (Volatile.Read(ref _activeMmfReaders) > 0)
            {
                spin.SpinOnce();
            }

            lock (_lock)
            {
                if (_basePointer != null)
                {
                    _accessor?.SafeMemoryMappedViewHandle.ReleasePointer();
                    _basePointer = null;
                }
                _accessor?.Dispose();
                _mmf?.Dispose();
                _fs?.Dispose();
            }
            GC.SuppressFinalize(this);
        }

        public unsafe struct CsrEdgeEnumerator
        {
            private readonly CsrGraphStore? _store;
            private int _currentIndex;
            private readonly int _endIndex;
            private readonly int* _pColumns;
            private readonly int* _pRelations;
            private readonly float* _pWeights;
            private readonly bool _hasWeights;

            public CsrEdgeEnumerator(CsrGraphStore store, int startIndex, int endIndex)
            {
                ArgumentNullException.ThrowIfNull(store);
                ObjectDisposedException.ThrowIf(Volatile.Read(ref store._disposed) != 0, store);

                _store = store;
                _currentIndex = startIndex;
                _endIndex = endIndex;
                _hasWeights = store._edgeWeightsStart >= 0;

                if (store._basePointer != null)
                {
                    _pColumns = (int*)(store._basePointer + store._columnIndicesStart);
                    _pRelations = (int*)(store._basePointer + store._edgeRelationsStart);
                    _pWeights = _hasWeights
                        ? (float*)(store._basePointer + store._edgeWeightsStart)
                        : null;
                }
                else
                {
                    _pColumns = null;
                    _pRelations = null;
                    _pWeights = null;
                }
            }

            public bool MoveNext()
            {
                if (_store == null) return false;
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _store._disposed) != 0, _store);
                return _currentIndex < _endIndex;
            }

            public int CurrentTargetNodeId
            {
                get
                {
                    if (_store == null) throw new InvalidOperationException("Enumerator is uninitialized.");
                    _store.EnterMmfAccess();
                    try
                    {
                        return _pColumns != null
                            ? _pColumns[_currentIndex]
                            : _store.ReadInt32(_store._columnIndicesStart + (long)_currentIndex * sizeof(int));
                    }
                    finally
                    {
                        _store.ExitMmfAccess();
                    }
                }
            }

            public int CurrentRelationId
            {
                get
                {
                    if (_store == null) throw new InvalidOperationException("Enumerator is uninitialized.");
                    _store.EnterMmfAccess();
                    try
                    {
                        return _pRelations != null
                            ? _pRelations[_currentIndex]
                            : _store.ReadInt32(_store._edgeRelationsStart + (long)_currentIndex * sizeof(int));
                    }
                    finally
                    {
                        _store.ExitMmfAccess();
                    }
                }
            }

            public float CurrentWeight
            {
                get
                {
                    if (_store == null) throw new InvalidOperationException("Enumerator is uninitialized.");
                    _store.EnterMmfAccess();
                    try
                    {
                        return !_hasWeights
                            ? 1.0f
                            : (_pWeights != null
                                ? _pWeights[_currentIndex]
                                : _store.ReadSingle(_store._edgeWeightsStart + (long)_currentIndex * sizeof(float)));
                    }
                    finally
                    {
                        _store.ExitMmfAccess();
                    }
                }
            }

            public void Advance()
            {
                if (_store == null) return;
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _store._disposed) != 0, _store);
                _currentIndex++;
            }
        }
    }
}
