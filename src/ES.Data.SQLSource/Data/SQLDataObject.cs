using Microsoft.Extensions.Logging;
using Fe.Core;
using Fe.Core.Interfaces;
using Fe.Core.Serialization;
using Fe.Data.Interfaces;
using System;

namespace ES.Data.SQLSource
{
    public abstract class SQLDataObject : SerializableBase, IDataObject
    {
        #region Members
        private DateTime _creationDate = DateTime.Now;
        #endregion

        #region Properties
        public Type DataType
        {
            get
            {
                try
                {
                    return _getDataType();
                }
                catch (Exception exc)
                {
                    Logging.Error($"Error getting DataType for SQLDataObject: {exc.Message}");
                }

                return null;
            }
        }

        public DateTime CreationDate => _creationDate;

        public ISerializable Value => this;

        public object ResolvedBase
        {
            get 
            {
                try
                {
                    return _getResolvedBase();
                }
                catch (Exception exc)
                {
                    Logging.Error("Exception during abstract _getResolvedBase call", exc);

                    return null;
                }
            }
        }
        #endregion

        #region Events

        #endregion

        #region Constructor
        public SQLDataObject() { }
        #endregion
        
        #region Methods

        #endregion

        #region Abstract
        protected virtual object _getResolvedBase()
        {
            return Value;
        }

        protected abstract Type _getDataType();

        protected override bool _deserialize(string input)
        {
            Logging.Debug($"_deserialize called with input: {input}");

            return true;
        }

        protected override bool _getSerializedOutput(out string output)
        {
            throw new NotImplementedException(); // TODO
        }
        #endregion
    }
}
