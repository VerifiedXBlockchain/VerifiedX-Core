namespace VerifiedXCore.Data
{
    /// <summary>
    /// A block-start or block-end step found this node's own state missing something every node that applied the chain
    /// holds (state built by an older release, a store this node failed to write). It is a fault of this node, like a
    /// storage error, so <see cref="StateData.IsNodeLocalFault"/> counts it and the block is flagged as not applied here;
    /// a throw caused by a block's data is the same on every node and does not flag it.
    /// </summary>
    public sealed class NodeStateFaultException : InvalidOperationException
    {
        public NodeStateFaultException(string message, Exception? inner = null) : base(message, inner) { }

        /// <summary>
        /// A read of this node's own store that takes nothing from a transaction but a key: whatever it throws (a disk or
        /// lock fault, a closed database, a row that no longer reads) is a fault of this node, thrown as one, never an
        /// answer such as "nothing recorded". In validation the transaction or block is then not taken now and is asked
        /// again; in a block's apply the step fails and the block is flagged.
        /// </summary>
        public static T OnRead<T>(string what, Func<T> read)
        {
            try { return read(); }
            catch (NodeStateFaultException) { throw; }
            catch (Exception ex) { throw new NodeStateFaultException($"{what} could not be read on this node: {ex.Message}", ex); }
        }
    }
}
