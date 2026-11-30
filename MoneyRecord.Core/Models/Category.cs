using MoneyRecord.Helpers;
using SQLite;

namespace MoneyRecord.Models
{
    public class Category : IEntity
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public CategoryType Type { get; set; }

        /// <summary>
        /// Unicode code for Material Design Icon (e.g., "F025A" for the food icon)
        /// </summary>
        public string IconCode { get; set; } = "F0770"; // Default: tag icon

        /// <summary>
        /// The category debt payments' interest goes to (one per type, created by the app; see
        /// <see cref="Services.DebtLedger.InterestCategoryId"/>). Found by this mark, not by its name.
        /// </summary>
        public bool IsDebtInterest { get; set; }

        /// <summary>
        /// The "Travel" category trip expenses sit in while their trip is active (one, created by the app on first use, see
        /// <see cref="Services.TripService"/>). Found by this mark; not offered where an expense is entered without a trip.
        /// </summary>
        public bool IsTravel { get; set; }

        /// <summary>The household partner sees it by name (Stage 26.5); entries in a category that is not shared reach them as "Private".</summary>
        public bool IsShared { get; set; }

        /// <summary>
        /// Gets the displayable icon character from the unicode code
        /// </summary>
        [Ignore]
        public string DisplayIcon => IconHelper.GetCategoryDisplayIcon(IconCode);
    }

    public enum CategoryType
    {
        Income,
        Expense
    }

    /// <summary>
    /// Represents an icon option for category selection
    /// </summary>
    public class CategoryIcon : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
    {
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }

        public string DisplayIcon => IconHelper.GetCategoryDisplayIcon(Code);
    }
}
