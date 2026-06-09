using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VMS.TPS.Common.Model.API;
using VMS.TPS.Common.Model.Types;

namespace AutoPlanPlugin
{
    public class MainViewModel : INotifyPropertyChanged
    {
        private ScriptContext _scriptContext;

        public Patient Patient { get; set; }

        public StructureSet StructureSet { get; set; }

        public event PropertyChangedEventHandler PropertyChanged;

        //ObservableCollection is like a list that already inherits INotifyPropertyChanged, so it will automatically update the UI.

        public ObservableCollection<RapidPlanModel> RapidPlanModels { get; set; }

        //full property is the same as the properties above, but I can perform some actions when the property is set.

        private RapidPlanModel _selectedRapidPlanModel;

        public RapidPlanModel SelectedRapidPlanModel

        {

            get { return _selectedRapidPlanModel; }

            set

            {

                _selectedRapidPlanModel = value;

                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedRapidPlanModel)));
                SetModelStructures();

            }

        }



        public ObservableCollection<Tuple<string, string, string>> StructureMatches { get; set; }

        private string _outputText;
        private Dictionary<string, DoseValue> _targetMatches;
        private Dictionary<string, string> _structureMatches;

        public string OutputText

        {

            get { return _outputText; }

            set

            {

                _outputText = value;

                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OutputText)));

            }

        }

        public RelayCommand RunAutoPlan { get; private set; }
        //Set our constructor. Constructor is where we initializze variables and run default code.
        public MainViewModel(ScriptContext sc)
        {
            _scriptContext = sc;
            Patient = sc.Patient;
            StructureSet = sc.StructureSet;

            //initialize collections
            RapidPlanModels = new ObservableCollection<RapidPlanModel>();
            StructureMatches = new ObservableCollection<Tuple<string, string, string>>();
            GetRapidPlanModels();
            RunAutoPlan = new RelayCommand(OnAutoPlan);
        }

        private void OnAutoPlan(object obj)
        {
            OutputText = String.Empty;

            //required prior to any modifications on the patient.

            Patient.BeginModifications();

            //Create a course.

            string courseId = "C1 PROSTATE 2026";

            Course course = null;

            //LINQ => Language integrated query. (=> lambda)

            //collection.LinqExpression(placeholder => placeholder[.Property] [Condition])

            if (Patient.Courses.Any(c => c.Id.Equals(courseId, StringComparison.OrdinalIgnoreCase)))

            {

                course = Patient.Courses.First(c => c.Id.Equals(courseId, StringComparison.OrdinalIgnoreCase));

            }

            else

            {

                course = Patient.AddCourse();

                course.Id = courseId;

            }

            ExternalPlanSetup plan = course.AddExternalPlanSetup(StructureSet);

            OutputText += $"New Plan {plan.Id} created on course: {course.Id}";

            //Add a target and a prescription.

            //For single target prostate only 1 structure has DICOM type PTV. If multiple PTVs exist, more logic needed to find the target volume.

            Structure target = StructureSet.Structures.FirstOrDefault(st => st.DicomType == "PTV");

            StringBuilder errString = new StringBuilder();

            plan.SetTargetStructureIfNoDose(target, errString);

            plan.SetPrescription(28, new DoseValue(250, DoseValue.DoseUnit.cGy), 1.0);

            OutputText += $"\nPlan Rx set to {plan.TotalDose} in {plan.NumberOfFractions}fx on target {target.Id}";

            //set up beams for IMRT/VMAT optimization

            ExternalBeamMachineParameters parameters = new ExternalBeamMachineParameters(

                 "GS_TrueBeam",//Machine ID must be exact match.

                 "10X",//Energy must end in capital "X", do not include FFF here if FFF is requested.

                 600,

                 "ARC",//STATIC, ARC, SRS STATIC, SRS ARC. 

                 null);//Change to "FFF" if FFF beam is requested.

            for (int i = 0; i < 2; i++)

            {

                Beam b = plan.AddConformalArcBeam(parameters,

                    i % 2 == 0 ? 30.0 : 330.0,

                    20,

                    i % 2 == 0 ? 179 : 181,

                    i % 2 == 0 ? 181 : 179,

                    i % 2 == 0 ? GantryDirection.CounterClockwise : GantryDirection.Clockwise,

                    0,

                    target.CenterPoint);

                b.FitCollimatorToStructure(new FitToStructureMargins(10), target, true, true, false);

                b.FitArcOptimizationApertureToCollimatorJaws();

            }

            OutputText += $"{plan.Beams.Count()} IMRT beams ready for optimization.";

            //apply our DVH estimation models.

            OutputText += "calculating DVH Estimates...";

            plan.CalculateDVHEstimates(SelectedRapidPlanModel.Name, _targetMatches, _structureMatches);

            //normal tissue objective is not applied using RapidPlan in ESAPI.

            plan.OptimizationSetup.AddAutomaticNormalTissueObjective(100);//100 is priority.

            //add a ring and give it an upper objective.

            string ringId = "NS_Ring05";

            Structure ring = null;

            if (StructureSet.Structures.Any(st => st.Id.Equals(ringId, StringComparison.OrdinalIgnoreCase)))

            {

                ring = StructureSet.Structures.First(st => st.Id.Equals(ringId, StringComparison.OrdinalIgnoreCase));

            }

            else

            {

                ring = StructureSet.AddStructure("CONTROL", ringId);

                ring.SegmentVolume = target.Margin(5).Sub(target);//make a ring.

            }

            plan.OptimizationSetup.AddPointObjective(ring, OptimizationObjectiveOperator.Upper, 1.02 * plan.TotalDose, 0.0, 100);

            //add jaw tracking.

            plan.OptimizationSetup.UseJawTracking = true;

            OutputText += "Optimizing...";

            //plan.Optimize(new OptimizationOptionsIMRT(1000,

            //    OptimizationOption.RestartOptimization,

            //    OptimizationConvergenceOption.TerminateIfConverged,

            //    OptimizationIntermediateDoseOption.UseIntermediateDose,

            //    "Millennium 120"));

            plan.OptimizeVMAT(new OptimizationOptionsVMAT(OptimizationIntermediateDoseOption.UseIntermediateDose, "Millennium 120"));

            //Console.WriteLine("Calculating leaf motions...");

            //plan.CalculateLeafMotions();

            OutputText += "Calculating Dose...";

            plan.CalculateDose();

            OutputText += "Saving modifications...";

        }

        private void GetRapidPlanModels()
        {
            foreach (var rp in _scriptContext.Calculation.GetDvhEstimationModelSummaries())
            {
                RapidPlanModels.Add(new RapidPlanModel
                {
                    Name = rp.Name,
                    Description = $"{rp.Name} - {rp.TreatmentSite}",
                    TreatmentSite = rp.TreatmentSite
                });
            }
        }
        private void SetModelStructures()
        {
            StructureMatches.Clear();
            if (SelectedRapidPlanModel != null)
            {
                var rapidPlanModel = _scriptContext.Calculation.GetDvhEstimationModelSummaries()
            .FirstOrDefault(rp => rp.Name == SelectedRapidPlanModel.Name);
                //use the model to match up our structures.

                _targetMatches = new Dictionary<string, DoseValue>();

                _structureMatches = new Dictionary<string, string>();

                //Iterate through strucctureset structures and check for rapidplan matches based on the ID.

                //Get RapidPlan model structures.

                var rpStructures = _scriptContext.Calculation.GetDvhEstimationModelStructures(rapidPlanModel.ModelUID);

                foreach (var structure in StructureSet.Structures)

                {

                    //check first on ID.

                    if (rpStructures.Any(st => st.Id.Equals(structure.Id, StringComparison.OrdinalIgnoreCase)))

                    {

                        var rpStructure = rpStructures.First(st => st.Id.Equals(structure.Id, StringComparison.OrdinalIgnoreCase));

                        _structureMatches.Add(structure.Id, rpStructure.Id);//matches the structure.
                        StructureMatches.Add(new Tuple<string, string, string>(structure.Id, rpStructure.Id, "ID Match"));

                        Console.WriteLine($"Structure: {structure.Id} matched on ID");

                        if (rpStructure.StructureType == DVHEstimationStructureType.PTV)

                        {

                            //in this example the plan total dose is used for target dose. Logic updates needed for multiple dose levls.

                            _targetMatches.Add(structure.Id, new DoseValue(7000, DoseValue.DoseUnit.cGy));

                        }

                    }

                    else

                    {

                        if (structure.StructureCode != null)

                        {

                            //First where statement to filter our any structures in the rapidplan model that doe not havve a structure code.

                            //First Any statement is to iterate through all the codes in the rapidplan model structures.

                            // Second any statement is to check the code against the current structuree code.

                            if (rpStructures.Where(st => st.StructureCodes.Count() > 0).Any(st => st.StructureCodes.Any(code => code.Code.Equals(structure.StructureCode.Code, StringComparison.OrdinalIgnoreCase))))

                            {

                                var rpStructure = rpStructures.Where(st => st.StructureCodes.Count() > 0).First(st => st.StructureCodes.Any(code => code.Code.Equals(structure.StructureCode.Code, StringComparison.OrdinalIgnoreCase)));

                                _structureMatches.Add(structure.Id, rpStructure.Id);//matches the structure.

                                StructureMatches.Add(new Tuple<string, string, string>(structure.Id, rpStructure.Id, $"Code {structure.StructureCode.Code}"));

                                Console.WriteLine($"Structure: {structure.Id} matched on Code: {structure.StructureCode.Code}");

                                if (rpStructure.StructureType == DVHEstimationStructureType.PTV)

                                {

                                    //in this example the plan total dose is used for target dose. Logic updates needed for multiple dose levls.

                                    _targetMatches.Add(structure.Id, new DoseValue(7000, DoseValue.DoseUnit.cGy));

                                }

                            }

                        }

                    }

                }

            }
        }
    }
}
