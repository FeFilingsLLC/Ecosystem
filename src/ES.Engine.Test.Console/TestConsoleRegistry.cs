using Fe.Core.Interfaces.Registry;

namespace ES.Engine.Test.Console
{
    internal class TestConsoleRegistry : IRegistry
    {
        #region Members
        static Dictionary<string, string> _registry = new Dictionary<string, string>();
        #endregion

        #region Events
        public event RegValueChangedHandler RegValueChanged;
        #endregion

        #region Methods
        public bool Delete(string key)
        {
            if (_registry.ContainsKey(key))
            {
                _registry.Remove(key);

                return true;
            }

            return false;
        }

        public IList<string> GetChildren(string parentKey)
        {
            List<string> children = new List<string>();

            foreach (var key in _registry.Keys)
            {
                if (key.StartsWith(parentKey + "/"))
                {
                    string childKey = key.Substring(parentKey.Length + 1);

                    children.Add(childKey);
                }
            }

            return children;
        }

        public bool HasKey(string key)
        {
            return _registry.ContainsKey(key);
        }

        public bool TryGetValue(string key, out string value)
        {
            return _registry.TryGetValue(key, out value);
        }

        public bool TrySetValue(string key, string value)
        {
            if (_registry.ContainsKey(key))
            {
                _registry[key] = value;

                return true;
            }
            else
            {
                _registry.Add(key, value);

                return true;
            }
        }
        #endregion
    }
}
