using ES.Engine.CenterConsole.ViewModels.Base;
using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;

namespace ES.Engine.CenterConsole.ViewModels.Routines
{
    public class TaskParametersViewModel : RoutineManagerAPIAccess
    {
        #region Members
        private Configuration _config;
        private TaskParameterViewModel _selectedParameter;
        #endregion

        #region Properties

        #region Commands
        public ICommand AddParameterCommand => new Command(() => AddParameter());
        public ICommand RemoveParameterCommand => new Command(() => RemoveParameter());
        #endregion

        public ObservableCollection<TaskParameterViewModel> Parameters { get; set; } = new ObservableCollection<TaskParameterViewModel>();
        public TaskParameterViewModel SelectedParameter
        {
            get => _selectedParameter;
            set => SetProperty(ref _selectedParameter, value);
        }
        #endregion

        #region Constructor
        public TaskParametersViewModel(BaseViewModel parent) : base(parent)
        {
            if (parent is RoutineTaskViewModel taskVM)
                _config = taskVM.RoutineTask.Parameters;
            else
                throw new Exception("Tried to create task parameters view model with incorrect parent of type: " + parent.GetType().FullName);

            foreach (ConfigPair pair in _config.Pairs)
                Parameters.Add(new TaskParameterViewModel(this, pair));
        }
        #endregion

        #region Methods
        private void AddParameter()
        {
            var newPair = new ConfigPair()
            {
                Key = "NewKey",
                Value = "NewValue"
            };

            Parameters.Add(new TaskParameterViewModel(this, newPair));
        }

        private void RemoveParameter()
        {
            if (SelectedParameter != null)
                Parameters.Remove(SelectedParameter);

            SelectedParameter = null;
        }

        public override bool SaveChanges()
        {
            try
            {
                _config.Pairs.Clear();

                foreach (var param in Parameters)
                {
                    if (!param.SaveChanges())
                    {
                        Logging.Warn("Failed to save parameter changes, aborting save operation");

                        return false;
                    }

                    _config.Pairs.Add(param.ConfigPair);
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to save task parameters", exc);

                return false;
            }

            return true;
        }

        public override bool UndoChanges()
        {
            try
            {
                Parameters.Clear();

                foreach (var pair in _config.Pairs)
                    Parameters.Add(new TaskParameterViewModel(this, pair));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to undo task parameter changes", exc);

                return false;
            }

            return true;
        }
        #endregion
    }
}
