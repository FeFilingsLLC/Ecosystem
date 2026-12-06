using Fe.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Base
{
    public class RoutineManagerAPIAccess : BaseViewModel, ISaveable
    {
        #region Members
        private static ES.Routine.Clients.RoutineManagerClient _routineManagerClient;
        #endregion

        #region Properties
        protected ES.Routine.Clients.RoutineManagerClient RoutineManagerClient
        {
            get
            {
                if (_routineManagerClient == null)
                    _routineManagerClient = CreateClient();
                
                return _routineManagerClient;
            }
            set => SetProperty(ref _routineManagerClient, value);
        }
        #endregion

        #region Constructor
        public RoutineManagerAPIAccess(BaseViewModel parent) : base(parent)
        {

        }
        #endregion

        #region Methods
        private ES.Routine.Clients.RoutineManagerClient CreateClient()
        {
            try
            {
                return new ES.Routine.Clients.RoutineManagerClient();
            }
            catch (Exception ex)
            {
                Logging.Error($"Failed to create RoutineManagerClient: {ex}");

                return null;
            }
        }
        public virtual bool SaveChanges()
        {
            // Base implementation does nothing, override in derived class to implement saving
            return true;
        }

        public virtual bool UndoChanges() {
            // Base implementation does nothing, override in derived class to implement undoing changes
            return true;
        }

        #endregion
    }
}
