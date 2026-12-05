using Fe.Core;
using Fe.Core.Interfaces.NeuralNets;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;

namespace ES.MockNetworkHandler.Models
{
    public partial class NetworkManager : INetworkManager
    {
        #region Members
        private IDictionary<string, INetwork> _networks = new Dictionary<string, INetwork>();
        #endregion

        #region Properties
        public ICollection<INetwork> Networks => _networks.Values;

        public int Count => _networks.Count;

        public bool IsReadOnly => false;
        #endregion

        #region Events
        public event NotifyCollectionChangedEventHandler CollectionChanged;
        public event PropertyChangedEventHandler PropertyChanged;
        #endregion

        #region Methods
        public INetwork Add()
        {
            try
            {
                if (!CreateDefaultNetwork(out INetwork res))
                    throw new Exception("Failed to create default network");

                lock (_networks)
                {
                    _networks[res.Identifier] = res;
                }

                InvokeCollChange(NotifyCollectionChangedAction.Add, new List<INetwork>() { res });

                return res;
            }
            catch (Exception exc)
            {
                Logging.Error("Exception while adding mock network", exc);
            }

            return null;
        }

        public void Add(INetwork item)
        {
            lock (_networks)
            {
                if (_networks.ContainsKey(item.Identifier))
                    throw new Exception($"Network with Identifier: {item.Identifier} already in collection");

                _networks[item.Identifier] = item;
            }

            InvokeCollChange(NotifyCollectionChangedAction.Add, new List<INetwork>() { item });
        }

        public void Clear()
        {
            IList<INetwork> items = new List<INetwork>();
            lock ( _networks)
            {
                foreach (INetwork item in _networks.Values )
                    items.Add(item);

                _networks.Clear();
            }

            InvokeCollChange(NotifyCollectionChangedAction.Reset, items);
        }

        public bool Contains(INetwork item)
        {
            lock(_networks)
            {
                return _networks.ContainsKey(item.Identifier);
            }
        }

        public void CopyTo(INetwork[] array, int arrayIndex)
        {
            if (array == null) throw new ArgumentNullException("array");

            if (array.Length <= arrayIndex)
                throw new Exception($"Invalid index {arrayIndex} for array of length: {array.Length}");

            lock (_networks)
            {
                int curIndex = arrayIndex;
                foreach (INetwork net in _networks.Values)
                {
                    if (arrayIndex >= array.Length)
                        break;

                    array[arrayIndex++] = net;
                }
            }
        }

        public IEnumerator<INetwork> GetEnumerator()
        {
            IList<INetwork> rVal = new List<INetwork>();

            lock (_networks)
            {
                foreach (INetwork net in _networks.Values)
                    rVal.Add(net);
            }

            return rVal.GetEnumerator();
        }

        public bool Remove(INetwork item)
        {
            lock (_networks)
            {
                if (_networks.ContainsKey(item.Identifier))
                    return _networks.Remove(item.Identifier);
            }

            InvokeCollChange(NotifyCollectionChangedAction.Remove, new List<INetwork>() { item });

            return false;
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        private void InvokeCollChange(NotifyCollectionChangedAction action, IList<INetwork> changes)
        {
            try
            {
                CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(action, changes));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to invoke collection changed event", exc);
            }
        }
        #endregion
    }
}
