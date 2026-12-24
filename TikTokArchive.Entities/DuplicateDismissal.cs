using System.ComponentModel.DataAnnotations.Schema;

namespace TikTokArchive.Entities
{
    /// <summary>
    /// A pair of videos the user marked as "not duplicates", so the duplicate finder stops
    /// grouping them. Stored with the smaller Video.Id first so each pair has one row.
    /// Both sides cascade-delete with their video.
    /// </summary>
    public class DuplicateDismissal
    {
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public int Id { get; set; }

        public int VideoIdA { get; set; }
        public int VideoIdB { get; set; }

        public DateTime DismissedAt { get; set; }
    }
}
