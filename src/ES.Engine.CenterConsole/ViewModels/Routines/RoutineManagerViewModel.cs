using ES.Engine.CenterConsole.ViewModels.Base;
using Fe.Core;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;

namespace ES.Engine.CenterConsole.ViewModels.Routines
{
    public class RoutineManagerViewModel : RoutineManagerAPIAccess
    {
        #region Members
        private RoutineViewModel _selectedRoutine;
        #endregion

        #region Properties

        #region Command
        public ICommand AddRoutineCommand => new Command(() => AddRoutine());
        public ICommand RemoveRoutineCommand => new Command(() => RemoveRoutine());
        public ICommand SaveRoutineCommand => new Command(() => SaveChanges());
        public ICommand UndoChangesCommand => new Command(() => UndoChanges());
        public ICommand AddTaskCommand => new Command(() => AddTask());
        public ICommand RemoveTaskCommand => new Command(() => RemoveTask());
        #endregion

        public ObservableCollection<RoutineViewModel> Routines { get; set; } = new ObservableCollection<RoutineViewModel>();
        public RoutineViewModel SelectedRoutine
        {
            get => _selectedRoutine;
            set => SetProperty(ref _selectedRoutine, value);
        }
        #endregion

        #region Constructor
        public RoutineManagerViewModel(BaseViewModel parent) : base(parent)
        {
            // Get all routines from the service and create view models for them
            if (!RoutineManagerClient.GetRoutineIds(out var routineIds))
            {
                Logging.Warn("Failed to get routine ids from service, unable to populate routine list");

                return;
            }

            foreach (var routineId in routineIds)
                if (RoutineManagerClient.GetRoutine(routineId, out var routine))
                    Routines.Add(new RoutineViewModel(this, routine));
        }
        #endregion

        #region Methods
        private void AddTask()
        {
            if (SelectedRoutine == null)
                return;
            SelectedRoutine.AddTask();
        }

        private void RemoveTask()
        {
            if (SelectedRoutine == null)
                return;
            SelectedRoutine.RemoveSelectedTask();
        }

        private void AddRoutine()
        {
            ES.Proto.Routine.Routine routine = new ES.Proto.Routine.Routine()
            {
                Routinename = "New Routine",
                Routineid = Guid.NewGuid().ToString(),
                Enabled = false,
                Schedule = new ES.Proto.Routine.Schedule() { Cron = "* * * * *" }
            };

            if (RoutineManagerClient.AddRoutine(routine))
                Routines.Add(new RoutineViewModel(this, routine));
        }

        private void RemoveRoutine()
        {
            if (SelectedRoutine == null)
                return;

            if (RoutineManagerClient.DeleteRoutine(SelectedRoutine.Routine.Routineid))
                Routines.Remove(SelectedRoutine);
        }

        public override bool SaveChanges()
        {
            if (SelectedRoutine == null)
                return false;

            return SelectedRoutine.SaveChanges();
        }

        public override bool UndoChanges()
        {
            if (SelectedRoutine == null)
                return false;

            return SelectedRoutine.UndoChanges();
        }
        #endregion
    }
}
