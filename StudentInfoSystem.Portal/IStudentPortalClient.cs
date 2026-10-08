using System.Threading.Tasks;

namespace StudentInfoSystem.Portal
{
    public interface IStudentPortalClient
    {
        Task<bool> LoginAsync(string username, string password);
        Task<string> GetHomePageAsync();
        Task<string> GetStudentDetailAsync();
        Task<string> GetGradePageAsync();
        Task<string> GetHistoryGradeAsync();
        Task<string> GetGradeSearchAsync(string semesterId, string projectType);
        Task<string> GetCourseTablePageAsync();
        Task<string> GetCourseTableDataAsync(string semesterId, string projectId, string ids, string kind);

        /// <summary>
        /// 结束本次使用。对缓存实现而言只释放"本次调用"持有的引用，
        /// <b>不</b>销毁共享会话；会话由 TTL 或 ClearUser 回收。
        /// </summary>
        Task ReleaseAsync();

        /// <summary>
        /// 真正注销：通知教务系统登出并丢弃会话。
        /// 仅在用户显式登出时调用，不要放在请求的 finally 里。
        /// </summary>
        Task LogoutAsync();
    }
}
