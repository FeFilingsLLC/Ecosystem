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

        /// <summary>
        /// The routines, GROUPED: the ones filed under the same name together, and the ones filed nowhere
        /// last, so a long list is still a list someone can read.
        ///
        /// ⚠️ ORDERED ONCE HERE, FROM THE ROUTINE'S OWN `group` — never re-sorted by hand and never ordered
        /// differently per console. The group is the only thing that says two routines are related, so the
        /// order it implies has to come from the same field everywhere.
        /// </summary>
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

            Sort();
        }

        /// <summary>
        /// Filed-together first, the ones filed nowhere last, alphabetical within each. ⚠️ An empty group
        /// sorts to the END on purpose: "no group" is the absence of a decision, not a group called "".
        /// </summary>
        private void Sort()
        {
            var ordered = Routines
                .OrderBy(r => string.IsNullOrEmpty(r.Group) ? 1 : 0)
                .ThenBy(r => r.Group, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (int index = 0; index < ordered.Count; index++)
            {
                int current = Routines.IndexOf(ordered[index]);

                if (current != index)
                    Routines.Move(current, index);
            }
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
            {
                Routines.Add(new RoutineViewModel(this, routine));

                // Re-sorted rather than appended: a new routine that belongs to an existing group belongs
                // WITH it, and a list that only ever grows at the bottom stops being a grouping.
                Sort();
            }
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
