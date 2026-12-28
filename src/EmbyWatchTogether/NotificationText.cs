using System;
using System.Collections.Generic;

namespace Emby.Plugins.WatchTogether
{
    /// <summary>Fixed system notices only. Never pass user-authored messages here.</summary>
    internal static class NotificationText
    {
        private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>
        {
            ["一起观看"] = "Watch Together",
            ["对方已停止播放，同步已暂停"] = "The other participant stopped playback. Synchronization is paused.",
            ["正在自动重新同步，请稍候"] = "Automatically resynchronizing. Please wait.",
            ["双方打开了不同视频，已暂停同步；请打开同一视频"] = "Different videos are open. Synchronization is paused; please open the same video.",
            ["正在等待另一端载入，准备好后会自动继续"] = "Waiting for the other participant to load. Playback will resume when ready.",
            ["本次跟随未完成，请在房间中手动重新同步"] = "Following the media change did not complete. Please resync from the room.",
            ["已跟随切换，同步完成"] = "Media change followed. Synchronization complete.",
            ["播放进度已对齐"] = "Playback positions are aligned.",
            ["对方已加入房间，请打开同一视频"] = "The other participant joined the room. Please open the same video.",
            ["对方已退出房间，自动同步已停止"] = "The other participant left the room. Automatic synchronization has stopped.",
            ["管理员已请求暂停播放"] = "An administrator requested that playback be paused.",
            ["管理员已请求继续播放"] = "An administrator requested that playback resume.",
            ["管理员已发起重新同步，请稍候"] = "An administrator requested resynchronization. Please wait.",
            ["参与者已请求重新同步，请稍候"] = "A participant requested resynchronization. Please wait.",
            ["对方已暂停播放"] = "The other participant paused playback.",
            ["对方已继续播放"] = "The other participant resumed playback.",
            ["对方已调整播放进度"] = "The other participant adjusted the playback position.",
            ["对方已缓冲完成，继续播放"] = "Buffering finished. Resuming playback."
        };

        private static readonly IReadOnlyDictionary<string, string> TraditionalChinese = new Dictionary<string, string>
        {
            ["一起观看"] = "一起觀看",
            ["对方已停止播放，同步已暂停"] = "對方已停止播放，同步已暫停",
            ["正在自动重新同步，请稍候"] = "正在自動重新同步，請稍候",
            ["双方打开了不同视频，已暂停同步；请打开同一视频"] = "雙方開啟了不同影片，已暫停同步；請開啟相同影片",
            ["正在等待另一端载入，准备好后会自动继续"] = "正在等待另一端載入，準備好後會自動繼續",
            ["本次跟随未完成，请在房间中手动重新同步"] = "本次跟隨未完成，請在房間中手動重新同步",
            ["已跟随切换，同步完成"] = "已跟隨切換，同步完成",
            ["播放进度已对齐"] = "播放進度已對齊",
            ["对方已加入房间，请打开同一视频"] = "對方已加入房間，請開啟相同影片",
            ["对方已退出房间，自动同步已停止"] = "對方已退出房間，自動同步已停止",
            ["管理员已请求暂停播放"] = "管理員已請求暫停播放",
            ["管理员已请求继续播放"] = "管理員已請求繼續播放",
            ["管理员已发起重新同步，请稍候"] = "管理員已發起重新同步，請稍候",
            ["参与者已请求重新同步，请稍候"] = "參與者已請求重新同步，請稍候",
            ["对方已暂停播放"] = "對方已暫停播放",
            ["对方已继续播放"] = "對方已繼續播放",
            ["对方已调整播放进度"] = "對方已調整播放進度",
            ["对方已缓冲完成，继续播放"] = "對方已緩衝完成，繼續播放"
        };

        private static readonly IReadOnlyDictionary<string, string> Japanese = new Dictionary<string, string>
        {
            ["一起观看"] = "一緒に視聴",
            ["对方已停止播放，同步已暂停"] = "相手が再生を停止したため、同期を一時停止しました。",
            ["正在自动重新同步，请稍候"] = "自動で再同期しています。しばらくお待ちください。",
            ["双方打开了不同视频，已暂停同步；请打开同一视频"] = "別々の動画が開かれているため、同期を一時停止しました。同じ動画を開いてください。",
            ["正在等待另一端载入，准备好后会自动继续"] = "相手側の読み込みを待っています。準備ができ次第、再生を再開します。",
            ["本次跟随未完成，请在房间中手动重新同步"] = "動画の切り替えに追従できませんでした。ルームから再同期してください。",
            ["已跟随切换，同步完成"] = "動画が切り替わり、同期が完了しました。",
            ["播放进度已对齐"] = "再生位置がそろいました。",
            ["对方已加入房间，请打开同一视频"] = "相手がルームに参加しました。同じ動画を開いてください。",
            ["对方已退出房间，自动同步已停止"] = "相手がルームを退出したため、自動同期を停止しました。",
            ["管理员已请求暂停播放"] = "管理者が再生の一時停止をリクエストしました。",
            ["管理员已请求继续播放"] = "管理者が再生の再開をリクエストしました。",
            ["管理员已发起重新同步，请稍候"] = "管理者が再同期をリクエストしました。しばらくお待ちください。",
            ["参与者已请求重新同步，请稍候"] = "参加者が再同期をリクエストしました。しばらくお待ちください。",
            ["对方已暂停播放"] = "相手が再生を一時停止しました。",
            ["对方已继续播放"] = "相手が再生を再開しました。",
            ["对方已调整播放进度"] = "相手が再生位置を変更しました。",
            ["对方已缓冲完成，继续播放"] = "バッファリングが完了しました。再生を再開します。"
        };

        private static readonly IReadOnlyDictionary<string, string> Korean = new Dictionary<string, string>
        {
            ["一起观看"] = "함께 보기",
            ["对方已停止播放，同步已暂停"] = "상대방이 재생을 중지하여 동기화를 일시 정지했습니다.",
            ["正在自动重新同步，请稍候"] = "자동으로 다시 동기화하는 중입니다. 잠시 기다려 주세요.",
            ["双方打开了不同视频，已暂停同步；请打开同一视频"] = "서로 다른 동영상이 열려 있어 동기화를 일시 정지했습니다. 같은 동영상을 열어 주세요.",
            ["正在等待另一端载入，准备好后会自动继续"] = "상대방의 동영상이 로드되기를 기다리는 중입니다. 준비되면 재생을 계속합니다.",
            ["本次跟随未完成，请在房间中手动重新同步"] = "동영상 전환을 따라가지 못했습니다. 방에서 다시 동기화해 주세요.",
            ["已跟随切换，同步完成"] = "동영상 전환과 동기화를 완료했습니다.",
            ["播放进度已对齐"] = "재생 위치를 맞췄습니다.",
            ["对方已加入房间，请打开同一视频"] = "상대방이 방에 참가했습니다. 같은 동영상을 열어 주세요.",
            ["对方已退出房间，自动同步已停止"] = "상대방이 방에서 나가 자동 동기화가 중지되었습니다.",
            ["管理员已请求暂停播放"] = "관리자가 재생 일시 정지를 요청했습니다.",
            ["管理员已请求继续播放"] = "관리자가 재생 재개를 요청했습니다.",
            ["管理员已发起重新同步，请稍候"] = "관리자가 다시 동기화를 요청했습니다. 잠시 기다려 주세요.",
            ["参与者已请求重新同步，请稍候"] = "참가자가 다시 동기화를 요청했습니다. 잠시 기다려 주세요.",
            ["对方已暂停播放"] = "상대방이 재생을 일시 정지했습니다.",
            ["对方已继续播放"] = "상대방이 재생을 다시 시작했습니다.",
            ["对方已调整播放进度"] = "상대방이 재생 위치를 변경했습니다.",
            ["对方已缓冲完成，继续播放"] = "버퍼링이 완료되어 재생을 계속합니다."
        };

        private static readonly IReadOnlyDictionary<string, string> Russian = new Dictionary<string, string>
        {
            ["一起观看"] = "Совместный просмотр",
            ["对方已停止播放，同步已暂停"] = "Другой участник остановил воспроизведение. Синхронизация приостановлена.",
            ["正在自动重新同步，请稍候"] = "Идёт автоматическая синхронизация. Подождите немного.",
            ["双方打开了不同视频，已暂停同步；请打开同一视频"] = "Открыты разные видео. Синхронизация приостановлена. Откройте одно и то же видео.",
            ["正在等待另一端载入，准备好后会自动继续"] = "Ожидаем загрузки у другого участника. Воспроизведение продолжится, когда видео будет готово.",
            ["本次跟随未完成，请在房间中手动重新同步"] = "Не удалось завершить переход на другое видео. Запустите повторную синхронизацию в комнате.",
            ["已跟随切换，同步完成"] = "Переход на другое видео выполнен. Синхронизация завершена.",
            ["播放进度已对齐"] = "Позиции воспроизведения синхронизированы.",
            ["对方已加入房间，请打开同一视频"] = "Другой участник вошёл в комнату. Откройте одно и то же видео.",
            ["对方已退出房间，自动同步已停止"] = "Другой участник вышел из комнаты. Автоматическая синхронизация остановлена.",
            ["管理员已请求暂停播放"] = "Администратор запросил паузу воспроизведения.",
            ["管理员已请求继续播放"] = "Администратор запросил возобновление воспроизведения.",
            ["管理员已发起重新同步，请稍候"] = "Администратор запросил повторную синхронизацию. Подождите немного.",
            ["参与者已请求重新同步，请稍候"] = "Участник запросил повторную синхронизацию. Подождите немного.",
            ["对方已暂停播放"] = "Другой участник поставил воспроизведение на паузу.",
            ["对方已继续播放"] = "Другой участник возобновил воспроизведение.",
            ["对方已调整播放进度"] = "Другой участник изменил позицию воспроизведения.",
            ["对方已缓冲完成，继续播放"] = "Буферизация завершена. Воспроизведение продолжается."
        };

        private static readonly IReadOnlyDictionary<string, string> French = new Dictionary<string, string>
        {
            ["一起观看"] = "Regarder ensemble",
            ["对方已停止播放，同步已暂停"] = "L’autre participant a arrêté la lecture. La synchronisation est suspendue.",
            ["正在自动重新同步，请稍候"] = "Resynchronisation automatique en cours. Patientez un instant.",
            ["双方打开了不同视频，已暂停同步；请打开同一视频"] = "Les participants ont ouvert des vidéos différentes. La synchronisation est suspendue. Ouvrez la même vidéo.",
            ["正在等待另一端载入，准备好后会自动继续"] = "En attente du chargement chez l’autre participant. La lecture reprendra dès que possible.",
            ["本次跟随未完成，请在房间中手动重新同步"] = "Le changement de vidéo n’a pas abouti. Relancez la synchronisation depuis le salon.",
            ["已跟随切换，同步完成"] = "Le changement de vidéo a été suivi. La synchronisation est terminée.",
            ["播放进度已对齐"] = "Les positions de lecture sont synchronisées.",
            ["对方已加入房间，请打开同一视频"] = "L’autre participant a rejoint le salon. Ouvrez la même vidéo.",
            ["对方已退出房间，自动同步已停止"] = "L’autre participant a quitté le salon. La synchronisation automatique est arrêtée.",
            ["管理员已请求暂停播放"] = "Un administrateur a demandé de mettre la lecture en pause.",
            ["管理员已请求继续播放"] = "Un administrateur a demandé de reprendre la lecture.",
            ["管理员已发起重新同步，请稍候"] = "Un administrateur a demandé une resynchronisation. Patientez un instant.",
            ["参与者已请求重新同步，请稍候"] = "Un participant a demandé une resynchronisation. Patientez un instant.",
            ["对方已暂停播放"] = "L’autre participant a mis la lecture en pause.",
            ["对方已继续播放"] = "L’autre participant a repris la lecture.",
            ["对方已调整播放进度"] = "L’autre participant a ajusté la position de lecture.",
            ["对方已缓冲完成，继续播放"] = "Mise en mémoire tampon terminée. Reprise de la lecture."
        };

        private static readonly IReadOnlyDictionary<string, string> German = new Dictionary<string, string>
        {
            ["一起观看"] = "Gemeinsam schauen",
            ["对方已停止播放，同步已暂停"] = "Die andere Person hat die Wiedergabe gestoppt. Die Synchronisierung ist unterbrochen.",
            ["正在自动重新同步，请稍候"] = "Die Wiedergabe wird automatisch neu synchronisiert. Bitte kurz warten.",
            ["双方打开了不同视频，已暂停同步；请打开同一视频"] = "Es wurden verschiedene Videos geöffnet. Die Synchronisierung ist unterbrochen. Öffnet dasselbe Video.",
            ["正在等待另一端载入，准备好后会自动继续"] = "Das Video der anderen Person wird noch geladen. Sobald es bereit ist, geht die Wiedergabe weiter.",
            ["本次跟随未完成，请在房间中手动重新同步"] = "Der Videowechsel konnte nicht abgeschlossen werden. Startet die Synchronisierung im Raum erneut.",
            ["已跟随切换，同步完成"] = "Der Videowechsel wurde übernommen. Die Synchronisierung ist abgeschlossen.",
            ["播放进度已对齐"] = "Die Wiedergabepositionen sind synchronisiert.",
            ["对方已加入房间，请打开同一视频"] = "Die andere Person ist dem Raum beigetreten. Öffnet dasselbe Video.",
            ["对方已退出房间，自动同步已停止"] = "Die andere Person hat den Raum verlassen. Die automatische Synchronisierung wurde beendet.",
            ["管理员已请求暂停播放"] = "Ein Administrator hat angefordert, die Wiedergabe zu pausieren.",
            ["管理员已请求继续播放"] = "Ein Administrator hat angefordert, die Wiedergabe fortzusetzen.",
            ["管理员已发起重新同步，请稍候"] = "Die Administration hat eine erneute Synchronisierung angefordert. Bitte kurz warten.",
            ["参与者已请求重新同步，请稍候"] = "Ein Teilnehmer hat eine erneute Synchronisierung angefordert. Bitte kurz warten.",
            ["对方已暂停播放"] = "Die andere Person hat die Wiedergabe pausiert.",
            ["对方已继续播放"] = "Die andere Person hat die Wiedergabe fortgesetzt.",
            ["对方已调整播放进度"] = "Die andere Person hat die Wiedergabeposition geändert.",
            ["对方已缓冲完成，继续播放"] = "Pufferung abgeschlossen. Die Wiedergabe wird fortgesetzt."
        };

        private static readonly IReadOnlyDictionary<string, string> Spanish = new Dictionary<string, string>
        {
            ["一起观看"] = "Ver juntos",
            ["对方已停止播放，同步已暂停"] = "El otro participante detuvo la reproducción. La sincronización está en pausa.",
            ["正在自动重新同步，请稍候"] = "Resincronizando automáticamente. Un momento.",
            ["双方打开了不同视频，已暂停同步；请打开同一视频"] = "Hay vídeos distintos abiertos. La sincronización está en pausa; abran el mismo vídeo.",
            ["正在等待另一端载入，准备好后会自动继续"] = "Esperando a que cargue el vídeo del otro participante. La reproducción se reanudará cuando esté listo.",
            ["本次跟随未完成，请在房间中手动重新同步"] = "No se completó el cambio de vídeo. Resincroniza desde la sala.",
            ["已跟随切换，同步完成"] = "Se completó el cambio de vídeo y la sincronización.",
            ["播放进度已对齐"] = "Las posiciones de reproducción están sincronizadas.",
            ["对方已加入房间，请打开同一视频"] = "El otro participante se unió a la sala. Abran el mismo vídeo.",
            ["对方已退出房间，自动同步已停止"] = "El otro participante salió de la sala. Se detuvo la sincronización automática.",
            ["管理员已请求暂停播放"] = "Un administrador ha solicitado pausar la reproducción.",
            ["管理员已请求继续播放"] = "Un administrador ha solicitado reanudar la reproducción.",
            ["管理员已发起重新同步，请稍候"] = "Un administrador solicitó resincronizar. Un momento.",
            ["参与者已请求重新同步，请稍候"] = "Un participante solicitó resincronizar. Un momento.",
            ["对方已暂停播放"] = "El otro participante pausó la reproducción.",
            ["对方已继续播放"] = "El otro participante reanudó la reproducción.",
            ["对方已调整播放进度"] = "El otro participante ajustó la posición de reproducción.",
            ["对方已缓冲完成，继续播放"] = "Carga completada. Reanudando la reproducción."
        };

        private static readonly IReadOnlyDictionary<string, string> BrazilianPortuguese = new Dictionary<string, string>
        {
            ["一起观看"] = "Assistir juntos",
            ["对方已停止播放，同步已暂停"] = "O outro participante parou a reprodução. A sincronização está pausada.",
            ["正在自动重新同步，请稍候"] = "Ressincronizando automaticamente. Aguarde.",
            ["双方打开了不同视频，已暂停同步；请打开同一视频"] = "Há vídeos diferentes abertos. A sincronização está pausada; abram o mesmo vídeo.",
            ["正在等待另一端载入，准备好后会自动继续"] = "Aguardando o vídeo carregar para o outro participante. A reprodução será retomada quando estiver pronto.",
            ["本次跟随未完成，请在房间中手动重新同步"] = "A troca de vídeo não foi concluída. Ressincronize pela sala.",
            ["已跟随切换，同步完成"] = "A troca de vídeo e a sincronização foram concluídas.",
            ["播放进度已对齐"] = "As posições de reprodução estão sincronizadas.",
            ["对方已加入房间，请打开同一视频"] = "O outro participante entrou na sala. Abram o mesmo vídeo.",
            ["对方已退出房间，自动同步已停止"] = "O outro participante saiu da sala. A sincronização automática parou.",
            ["管理员已请求暂停播放"] = "Um administrador solicitou que a reprodução fosse pausada.",
            ["管理员已请求继续播放"] = "Um administrador solicitou a retomada da reprodução.",
            ["管理员已发起重新同步，请稍候"] = "Um administrador solicitou a ressincronização. Aguarde.",
            ["参与者已请求重新同步，请稍候"] = "Um participante solicitou a ressincronização. Aguarde.",
            ["对方已暂停播放"] = "O outro participante pausou a reprodução.",
            ["对方已继续播放"] = "O outro participante retomou a reprodução.",
            ["对方已调整播放进度"] = "O outro participante ajustou a posição de reprodução.",
            ["对方已缓冲完成，继续播放"] = "Carregamento concluído. Retomando a reprodução."
        };

        private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Translations =
            new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["en"] = English,
                ["zh-Hant"] = TraditionalChinese,
                ["ja"] = Japanese,
                ["ko"] = Korean,
                ["ru"] = Russian,
                ["fr"] = French,
                ["de"] = German,
                ["es"] = Spanish,
                ["pt"] = BrazilianPortuguese,
            };

        internal static bool IsLanguage(string language) =>
            language == "zh" || (language != null && Translations.ContainsKey(language));

        public static string LanguageFor(string userId, Func<string, string> languageForUser)
        {
            try { var language = languageForUser?.Invoke(userId); return IsLanguage(language) ? language : "zh"; }
            catch { return "zh"; }
        }

        public static string Translate(string text, string userId, Func<string, string> languageForUser)
        {
            try
            {
                var language = languageForUser?.Invoke(userId);
                if (text != null && language != null && Translations.TryGetValue(language, out var dictionary) &&
                    dictionary.TryGetValue(text, out var translated)) return translated;
            }
            catch
            {
                // Advisory notices must remain independent of preferences and playback.
            }
            return text;
        }
    }
}
