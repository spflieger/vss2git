/* Copyright 2009 HPDI, LLC
 * 
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 * 
 *     http://www.apache.org/licenses/LICENSE-2.0
 * 
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System;
using System.Collections.Generic;
using System.IO;

namespace Hpdi.VssPhysicalLib
{
    /// <summary>
    /// Utility methods for merging and applying reverse-delta operations.
    /// </summary>
    /// <author>Trevor Robinson</author>
    public static class DeltaUtil
    {
        public static ICollection<DeltaOperation> Merge(
            IEnumerable<DeltaOperation> lastRevision,
            IEnumerable<DeltaOperation> priorRevision)
        {
            // Index the successor once. Reverse references can then jump to a
            // segment without rescanning all the segments before it.
            var successor = new List<DeltaOperation>();
            var ends = new List<long>();
            long length = 0;
            var sequential = false;
            foreach (var operation in lastRevision)
            {
                successor.Add(operation);
                length += operation.Length;
                ends.Add(length);
                sequential |= operation.Length <= 0 || length > int.MaxValue;
            }
            if (sequential)
            {
                // Preserve the existing simulator's edge-case behavior for
                // zero-length or invalid segments rather than reinterpret it.
                return MergeSequential(successor, priorRevision);
            }

            var result = new List<DeltaOperation>();
            foreach (var operation in priorRevision)
            {
                if (operation.Command == DeltaCommand.WriteLog)
                {
                    AppendOperation(result, operation);
                }
                else if (operation.Command == DeltaCommand.WriteSuccessor)
                {
                    long offset = Math.Max(0, operation.Offset);
                    var remaining = operation.Length;
                    int low = 0;
                    int high = ends.Count;
                    while (low < high)
                    {
                        int middle = low + (high - low) / 2;
                        if (ends[middle] <= offset)
                            low = middle + 1;
                        else
                            high = middle;
                    }
                    for (int index = low; remaining > 0 && index < successor.Count; ++index)
                    {
                        var source = successor[index];
                        long start = index == 0 ? 0 : ends[index - 1];
                        int within = (int)(offset - start);
                        int count = Math.Min(remaining, source.Length - within);
                        if (count > 0)
                        {
                            AppendOperation(result, source.Command == DeltaCommand.WriteLog
                                ? DeltaOperation.WriteLog(source.Data.Array, source.Data.Offset + within, count)
                                : DeltaOperation.WriteSuccessor(source.Offset + within, count));
                            offset += count;
                            remaining -= count;
                        }
                    }
                }
            }
            return result;
        }

        private static void AppendOperation(List<DeltaOperation> result, DeltaOperation operation)
        {
            if (result.Count > 0)
            {
                var previous = result[result.Count - 1];
                if (previous.Length > 0 && operation.Length > 0 &&
                    previous.Command == operation.Command &&
                    previous.Length <= int.MaxValue - operation.Length)
                {
                    if (operation.Command == DeltaCommand.WriteSuccessor &&
                        (long)previous.Offset + previous.Length == operation.Offset)
                    {
                        result[result.Count - 1] = DeltaOperation.WriteSuccessor(
                            previous.Offset, previous.Length + operation.Length);
                        return;
                    }
                    if (operation.Command == DeltaCommand.WriteLog &&
                        ReferenceEquals(previous.Data.Array, operation.Data.Array) &&
                        (long)previous.Data.Offset + previous.Length == operation.Data.Offset)
                    {
                        result[result.Count - 1] = DeltaOperation.WriteLog(previous.Data.Array,
                            previous.Data.Offset, previous.Length + operation.Length);
                        return;
                    }
                }
            }
            result.Add(operation);
        }

        private static ICollection<DeltaOperation> MergeSequential(
            IEnumerable<DeltaOperation> lastRevision, IEnumerable<DeltaOperation> priorRevision)
        {
            var result = new LinkedList<DeltaOperation>();
            using (var merger = new DeltaSimulator(lastRevision))
            {
                foreach (var operation in priorRevision)
                {
                    if (operation.Command == DeltaCommand.WriteLog)
                    {
                        result.AddLast(operation);
                    }
                    else if (operation.Command == DeltaCommand.WriteSuccessor)
                    {
                        merger.Seek(operation.Offset);
                        merger.Read(operation.Length,
                            delegate(byte[] data, int offset, int count)
                            {
                                result.AddLast(DeltaOperation.WriteLog(data, offset, count));
                                return count;
                            },
                            delegate(int offset, int count)
                            {
                                result.AddLast(DeltaOperation.WriteSuccessor(offset, count));
                                return count;
                            });
                    }
                }
            }
            return result;
        }

        public static void Apply(
            IEnumerable<DeltaOperation> operations,
            Stream input,
            Stream output)
        {
            const int COPY_BUFFER_SIZE = 4096;
            byte[] copyBuffer = null;
            foreach (DeltaOperation operation in operations)
            {
                switch (operation.Command)
                {
                    case DeltaCommand.WriteLog:
                        output.Write(operation.Data.Array,
                            operation.Data.Offset, operation.Data.Count);
                        break;
                    case DeltaCommand.WriteSuccessor:
                        input.Seek(operation.Offset, SeekOrigin.Begin);
                        if (copyBuffer == null)
                        {
                            copyBuffer = new byte[COPY_BUFFER_SIZE];
                        }
                        int remaining = operation.Length;
                        int offset = 0;
                        while (remaining > 0)
                        {
                            int count = input.Read(copyBuffer, offset, remaining);
                            if (count <= 0)
                            {
                                throw new IOException("Unexpected end of current revision file");
                            }
                            offset += count;
                            remaining -= count;
                        }
                        output.Write(copyBuffer, 0, offset);
                        break;
                }
            }
            output.Flush();
        }
    }
}
