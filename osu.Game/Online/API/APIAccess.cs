// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using osu.Framework.Bindables;
using osu.Framework.Development;
using osu.Framework.Extensions;
using osu.Framework.Extensions.ExceptionExtensions;
using osu.Framework.Extensions.ObjectExtensions;
using osu.Framework.Graphics.Containers;
using osu.Framework.Logging;
using osu.Game.Configuration;
using osu.Game.Localisation;
using osu.Game.Online.API.Requests;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Online.Chat;
using osu.Game.Online.Notifications.WebSocket;
using osu.Game.Overlays.Notifications;
using osu.Game.Rulesets;

namespace osu.Game.Online.API
{
    public partial class APIAccess : CompositeComponent, IAPIProvider
    {
        private readonly OsuGameBase game;
        private readonly OsuConfigManager config;

        private readonly string versionHash;

        private readonly OAuth authentication;

        private readonly Queue<APIRequest> queue = new Queue<APIRequest>();
        private APIRequest executingRequest;
        private APISwitchSubProfileResponse switchingProfile;
        private Action profileSwitchSucceeded;
        private Action<Exception> profileSwitchFailed;
        private long identityVersion;

        /// <summary>
        /// torii: los que ya salieron de la cola y estan esperando respuesta.
        ///
        /// flushQueue() solo fallaba lo que seguia DENTRO de queue, y antes eso alcanzaba porque
        /// habia como mucho uno afuera (el que corria inline). Ahora hay hasta seis, y si no se
        /// los trackea sobreviven al flush: siguen su viaje, y si en el medio corrio un Logout
        /// (que hace authentication.Clear()) salen SIN header Authorization, vuelven 401 y llaman
        /// a Logout de nuevo. Los que si alcanzan a volver 200 corren su Success despues del
        /// logout, dejando por ejemplo la lista de amigos repoblada con la sesion cerrada.
        ///
        /// Se protege con el mismo lock que queue para que flushQueue vea un estado consistente.
        /// </summary>
        private readonly HashSet<APIRequest> inFlight = new HashSet<APIRequest>();

        public EndpointConfiguration Endpoints { get; }

        // Torii: this client is hard-locked to the Torii server (see ToriiEndpointConfiguration),
        // so it's always a Torii endpoint and never the official osu.ppy.sh one. Kept as properties
        // so feature code that branches on endpoint trust reads naturally.
        internal bool IsLikelyToriiEndpoint => true;
        internal bool IsUnsafeOfficialEndpoint => false;

        /// <summary>
        /// The API response version.
        /// See: https://osu.ppy.sh/docs/index.html#api-versions
        /// </summary>
        public int APIVersion { get; }

        public Exception LastLoginError { get; private set; }

        public string ProvidedUsername { get; private set; }

        public string ScoreProcessingNoticeUrl { get; private set; } = string.Empty;

        public SessionVerificationMethod? SessionVerificationMethod { get; private set; }

        public string SecondFactorCode { get; private set; }

        private string password;

        public IBindable<APIUser> LocalUser => localUserState.User;

        public ILocalUserState LocalUserState => localUserState;
        private readonly LocalUserState localUserState;

        public INotificationsClient NotificationsClient { get; }

        public Language Language => game.CurrentLanguage.Value;

        protected bool HasLogin => authentication.Token.Value != null || (!string.IsNullOrEmpty(ProvidedUsername) && !string.IsNullOrEmpty(password));

        private readonly CancellationTokenSource cancellationToken = new CancellationTokenSource();
        private readonly AutoResetEvent wakeEvent = new AutoResetEvent(false);
        private readonly ManualResetEventSlim connectingDoneEvent = new ManualResetEventSlim(true);
        private readonly Logger log;

        [CanBeNull]
        public Action<Notification> PostNotification { get; set; }

        public APIAccess(OsuGameBase game, OsuConfigManager config, EndpointConfiguration endpoints, string versionHash)
        {
            this.game = game;
            this.config = config;
            this.versionHash = versionHash;

            if (game.IsDeployedBuild)
                APIVersion = game.AssemblyVersion.Major * 10000 + game.AssemblyVersion.Minor;
            else
            {
                var now = DateTimeOffset.Now;
                APIVersion = now.Year * 10000 + now.Month * 100 + now.Day;
            }

            Endpoints = endpoints;
            NotificationsClient = setUpNotificationsClient();

            authentication = new OAuth(endpoints.APIClientID, endpoints.APIClientSecret, Endpoints.APIUrl);

            log = Logger.GetLogger(LoggingTarget.Network);
            log.Add($@"API endpoint root: {Endpoints.APIUrl}");
            log.Add($@"API request version: {APIVersion}");

            ProvidedUsername = config.Get<string>(OsuSetting.Username);

            authentication.TokenString = config.Get<string>(OsuSetting.Token);
            authentication.Token.ValueChanged += onTokenChanged;

            AddInternal(localUserState = new LocalUserState(this, config));

            if (HasLogin)
            {
                // Early call to ensure the local user / "logged in" state is correct immediately.
                localUserState.SetPlaceholderLocalUser(ProvidedUsername);

                // This is required so that Queue() requests during startup sequence don't fail due to "not logged in".
                state.Value = APIState.Connecting;
            }

            var thread = new Thread(run)
            {
                Name = "APIAccess",
                IsBackground = true
            };

            state.BindValueChanged(val =>
            {
                // assume that any change from a failing state means that the previously set outage message is no longer valid.
                if (val.NewValue != APIState.Failing)
                    userFacingOutageMessage.Value = null;
            });

            thread.Start();
        }

        private WebSocketNotificationsClientConnector setUpNotificationsClient()
        {
            var connector = new WebSocketNotificationsClientConnector(this);

            connector.MessageReceived += msg =>
            {
                switch (msg.Event)
                {
                    case @"verified":
                        if (state.Value == APIState.RequiresSecondFactorAuth)
                        {
                            state.Value = APIState.Online;
                            completeProfileSwitch();
                        }
                        break;

                    case @"logout":
                        if (state.Value == APIState.Online)
                            Logout();

                        break;
                }
            };

            return connector;
        }

        private void onTokenChanged(ValueChangedEvent<OAuthToken> e) => config.SetValue(OsuSetting.Token, config.Get<bool>(OsuSetting.SavePassword) ? authentication.TokenString : string.Empty);

        void IAPIProvider.Schedule(Action action) => base.Schedule(action);

        public string AccessToken => authentication.RequestAccessToken();

        public Guid SessionIdentifier { get; } = Guid.NewGuid();

        /// <summary>
        /// Number of consecutive requests which failed due to network issues.
        /// </summary>
        private int failureCount;

        private readonly Stopwatch livenessStopwatch = new Stopwatch();

        /// <summary>
        /// Torii: guards the restriction lookup so the ~50ms reconnect loop doesn't fire
        /// a check per retry (or let a late retry overwrite what we already resolved).
        /// </summary>
        private bool restrictionCheckInProgress;

        /// <summary>
        /// The main API thread loop, which will continue to run until the game is shut down.
        /// </summary>
        private void run()
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (state.Value == APIState.Failing)
                {
                    log.Add($@"{nameof(APIAccess)} is in a failing state, waiting a bit before we try again...");
                    Thread.Sleep(5000);

                    // if the liveness probe actively returns a failure state, there's no need to be retrying anything
                    if (!probeLiveness(out _))
                        continue;

                    // In any other circumstance, let's attempt the full reconnection flow.
                }

                // torii: con un ruleset ajeno cargado no se conecta y punto. Un ruleset es
                // codigo con permisos totales dentro del juego, o sea relax o aim assist sin
                // tocar nada mas. Se corta aca arriba, antes de mandar credenciales a ningun
                // lado, y con la misma forma que el caso de "no hay login" para que el bucle
                // no quede girando caliente. Ver CustomRulesetGuard.
                if (CustomRulesetGuard.Any)
                {
                    if (LastLoginError == null)
                    {
                        LastLoginError = new CustomRulesetsLoadedException(CustomRulesetGuard.Detected);
                        log.Add($@"{nameof(APIAccess)} refusing to connect: custom rulesets loaded ({string.Join(@", ", CustomRulesetGuard.Detected)})");
                        reportCustomRulesets();
                    }

                    state.Value = APIState.Offline;
                    Thread.Sleep(1000);
                    continue;
                }

                // Ensure that we have valid credentials.
                // If not, setting the offline state will allow the game to prompt the user to provide new credentials.
                if (!HasLogin)
                {
                    state.Value = APIState.Offline;
                    wakeEvent.WaitOne(50);
                    continue;
                }

                Debug.Assert(HasLogin);

                // Ensure that we are in an online state. If not, attempt to connect.
                if (state.Value != APIState.Online)
                {
                    attemptConnect();

                    if (state.Value != APIState.Online)
                    {
                        wakeEvent.WaitOne(50);
                        continue;
                    }
                }

                // hard bail if we can't get a valid access token.
                if (authentication.RequestAccessToken() == null)
                {
                    Logout();
                    continue;
                }

                if (livenessStopwatch.Elapsed.TotalMinutes >= 1)
                {
                    bool alive = probeLiveness(out string reason);

                    if (!alive)
                    {
                        triggerOutage(reason);
                        livenessStopwatch.Stop();
                        continue;
                    }

                    livenessStopwatch.Restart();
                }

                processQueuedRequests();
                wakeEvent.WaitOne(50);
            }
        }

        /// <summary>
        /// Le avisa al server que encontramos rulesets ajenos, justo antes de no conectarnos.
        /// </summary>
        /// <remarks>
        /// Va sin autenticar porque no hay con que: los rulesets se detectan ANTES del login
        /// y por eso mismo no hay login. Lo unico que se puede mandar es el nombre que se
        /// estaba por usar.
        ///
        /// Es a proposito un aviso y no una barrera. Un cliente parcheado no manda esto, pero
        /// tampoco pasa el chequeo de hash del server, asi que igual no entra. Lo que esto
        /// agrega es que el staff se entere de quien lo intento en vez de que el jugador
        /// simplemente desaparezca.
        ///
        /// Se traga cualquier error: si el server no contesta, el jugador ya tiene su
        /// problema y sumarle un segundo no ayuda a nadie.
        /// </remarks>
        private void reportCustomRulesets()
        {
            string username = ProvidedUsername;
            string[] rulesets = CustomRulesetGuard.Detected.ToArray();

            Task.Run(() =>
            {
                try
                {
                    var req = new OsuWebRequest($@"{Endpoints.APIUrl}/api/private/client/custom-rulesets")
                    {
                        Method = HttpMethod.Post,
                        ContentType = @"application/json",
                        Timeout = 5000,
                    };

                    req.AddRaw(JsonConvert.SerializeObject(new
                    {
                        username,
                        rulesets,
                        client_hash = versionHash,
                    }));

                    req.Perform();
                }
                catch (Exception e)
                {
                    log.Add($@"Failed to report custom rulesets: {e.Message}");
                }
            });
        }

        /// <summary>
        /// Query the liveness probe to check whether to transition to / remain in <see cref="APIState.Failing"/> state.
        /// </summary>
        /// <returns>
        /// <see langword="true"/> if the liveness probe is disabled, returns that online functions are available, returns an unknown response, or cannot be reached.
        /// <see langword="false"/> if the liveness probe explicitly returns that online functions are not available. A user-facing message may be returned via <paramref name="reason"/>.
        /// </returns>
        private bool probeLiveness([CanBeNull] out string reason)
        {
            if (Endpoints.LivenessProbeUrl == null)
            {
                reason = null;
                return true;
            }

            var req = new OsuJsonWebRequest<LivenessProbeResponse>(Endpoints.LivenessProbeUrl);

            try
            {
                req.Perform();
            }
            catch (Exception ex)
            {
                Logger.Log($"Liveness probe failed: {ex}", LoggingTarget.Network);
                reason = null;
                return true;
            }

            if (req.Aborted || req.ResponseObject == null)
            {
                reason = null;
                return true;
            }

            reason = req.ResponseObject.Reason;
            return req.ResponseObject.Status != LivenessProbeResponse.LivenessStatus.Down;
        }

        private void triggerOutage(string reason)
        {
            state.Value = APIState.Failing;
            string userFacingMessage = reason ?? "Online functionality is not available due to an outage. Sorry for the inconvenience.";

            userFacingOutageMessage.Value = userFacingMessage;

            Schedule(() =>
            {
                if (PostNotification != null)
                    PostNotification?.Invoke(new OutageNotification(userFacingMessage));
                else
                    log.Add(userFacingMessage, LogLevel.Important);
            });
        }

        /// <summary>
        /// torii: cuantos requests de la cola pueden estar en vuelo a la vez.
        ///
        /// Seis es lo mismo que abre un navegador por host, y el servidor habla HTTP/2, asi que
        /// no hay riesgo de saturarlo. Mas que esto no compra nada: lo que se gana es solapar la
        /// latencia, y con seis ya se solapa casi toda.
        /// </summary>
        private const int max_concurrent_requests = 12;

        private readonly SemaphoreSlim concurrencySemaphore = new SemaphoreSlim(max_concurrent_requests, max_concurrent_requests);

        /// <summary>
        /// Dequeue from the queue and run requests until the queue is empty.
        /// </summary>
        /// <remarks>
        /// torii: esto corria de a UNO, sincronicamente (era el comentario original: "run each
        /// request synchronously"). Contra osu.ppy.sh no se nota, pero contra un server europeo
        /// desde Sudamerica son 190 ms por viaje: abrir un perfil dispara quince requests y eran
        /// 2,9 segundos de fila india antes de ver las top plays. Medido en el log de red del
        /// cliente, no estimado.
        ///
        /// Ahora se despachan hasta <see cref="max_concurrent_requests"/> en paralelo. El hilo de
        /// la API sigue siendo el unico que saca de la cola, asi que el orden de SALIDA se
        /// respeta; lo que se solapa es la espera de red.
        ///
        /// Lo que NO se toco a proposito: el flujo de conexion (attemptConnect, el refresh de
        /// token, el fetch del usuario local) llama a handleRequest por afuera de esta cola, asi
        /// que sigue siendo estrictamente secuencial. Eso es lo unico que de verdad tenia un
        /// contrato de orden.
        ///
        /// Y si algun request necesita correr solo, tiene la valvula de escape:
        /// <see cref="APIRequest.AllowConcurrentExecution"/> en false lo hace esperar a que se
        /// vacie lo que hay en vuelo y correr aislado.
        /// </remarks>
        private void processQueuedRequests()
        {
            while (true)
            {
                APIRequest req;

                lock (queue)
                {
                    if (queue.Count == 0 || state.Value != APIState.Online) return;

                    req = queue.Peek();

                    // Un request que pide correr solo espera a que se vacie lo que hay en vuelo.
                    // Se mira con Peek y recien se saca cuando se lo puede correr, asi no se
                    // pierde si hay que salir del metodo.
                    if (!req.AllowConcurrentExecution && concurrencySemaphore.CurrentCount < max_concurrent_requests)
                        return;

                    queue.Dequeue();
                }

                if (!req.AllowConcurrentExecution)
                {
                    handleRequest(req);
                    continue;
                }

                try
                {
                    concurrencySemaphore.Wait(cancellationToken.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                lock (queue)
                {
                    // Si mientras esperabamos el slot dejamos de estar online (falla o logout),
                    // este ya no sale. Sin esto se escapaba justo despues de un flushQueue.
                    if (state.Value != APIState.Online)
                    {
                        concurrencySemaphore.Release();
                        req.Fail(new WebRequestFlushedException(state.Value));
                        return;
                    }

                    inFlight.Add(req);
                }

                // LongRunning y no Task.Run: WebRequest.Perform() bloquea al llamador todo el
                // viaje (adentro hace StartNew(LongRunning).WaitSafely()), asi que con Task.Run
                // clavabamos hasta seis threads del pool esperando red. PerformAsync, dos metodos
                // mas abajo en el mismo archivo, ya usa LongRunning por esta misma razon. Y hay
                // requests de subida de mapas con Timeout de 10 minutos que van por esta cola.
                Task.Factory.StartNew(() =>
                {
                    try
                    {
                        handleRequest(req);
                    }
                    finally
                    {
                        lock (queue)
                            inFlight.Remove(req);

                        concurrencySemaphore.Release();
                    }
                }, TaskCreationOptions.LongRunning);
            }
        }

        /// <summary>
        /// From a non-connected state, perform a full connection flow, obtaining OAuth tokens and populating the local user and friends.
        /// </summary>
        /// <remarks>
        /// This method takes control of <see cref="state"/> and transitions from <see cref="APIState.Connecting"/> to either
        /// - <see cref="APIState.RequiresSecondFactorAuth"/> (pending 2fa)
        /// - <see cref="APIState.Online"/>  (successful connection)
        /// - <see cref="APIState.Failing"/> (failed connection but retrying)
        /// - <see cref="APIState.Offline"/> (failed and can't retry, clear credentials and require user interaction)
        /// </remarks>
        /// <returns>Whether the connection attempt was successful.</returns>
        private void attemptConnect()
        {
            long connectingIdentityVersion = identityVersion;
            if (LocalUser.IsDefault)
                Scheduler.Add(localUserState.SetPlaceholderLocalUser, ProvidedUsername, false);

            // save the username at this point, if the user requested for it to be.
            config.SetValue(OsuSetting.Username, config.Get<bool>(OsuSetting.SaveUsername) ? ProvidedUsername : string.Empty);

            // Torii: skip blocking liveness pre-probe on fresh interactive login and sub-profile switches
            // so we don't burn an extra full RTT before /oauth/token or /me/. Outage probing still runs
            // during APIState.Failing recovery and the 1-minute online keepalive check.
            if (switchingProfile == null && state.Value == APIState.Failing && !probeLiveness(out string reason))
            {
                triggerOutage(reason);
                return;
            }

            if (!authentication.HasValidAccessToken)
            {
                state.Value = APIState.Connecting;
                LastLoginError = null;

                try
                {
                    authentication.AuthenticateWithLogin(ProvidedUsername, password);
                }
                catch (WebRequestFlushedException)
                {
                    return;
                }
                catch (Exception e)
                {
                    //todo: this fails even on network-related issues. we should probably handle those differently.
                    LastLoginError = e;
                    log.Add($@"Login failed for username {ProvidedUsername} ({LastLoginError.Message})!");

                    Logout();
                    return;
                }
            }

            switch (state.Value)
            {
                case APIState.RequiresSecondFactorAuth:
                {
                    if (string.IsNullOrEmpty(SecondFactorCode))
                        return;

                    state.Value = APIState.Connecting;
                    LastLoginError = null;

                    var verificationRequest = new VerifySessionRequest(SecondFactorCode);

                    verificationRequest.Success += () =>
                    {
                        state.Value = APIState.Online;
                        completeProfileSwitch();
                    };
                    verificationRequest.Failure += ex =>
                    {
                        state.Value = APIState.RequiresSecondFactorAuth;

                        if (verificationRequest.RequiredVerificationMethod != null)
                        {
                            SessionVerificationMethod = verificationRequest.RequiredVerificationMethod;
                            LastLoginError = new APIException($"Must use {SessionVerificationMethod.GetDescription().ToLowerInvariant()} to complete verification.", ex);
                        }
                        else
                        {
                            LastLoginError = ex;
                        }

                        SecondFactorCode = null;
                    };

                    if (!handleRequest(verificationRequest))
                    {
                        state.Value = APIState.Failing;
                        return;
                    }

                    if (state.Value != APIState.Online)
                        return;

                    break;
                }

                default:
                {
                    var userReq = new GetMeRequest();

                    userReq.Failure += ex =>
                    {
                        if (ex is APIException apiException && apiException.StatusCode < HttpStatusCode.InternalServerError)
                        {
                            // Torii: a valid token whose /me fetch was rejected is usually an
                            // account restriction (the server 403s /me for restricted users).
                            // Ask the one endpoint that does NOT 403 a restricted user; if it
                            // confirms, stash the details as a RestrictedAccountException so the
                            // login form + ToriiRestrictionOverlay can explain why. Runs while
                            // the token is still valid; Logout() is deferred into the callback.
                            if (restrictionCheckInProgress)
                                return;

                            restrictionCheckInProgress = true;

                            var restrictionReq = new GetToriiUserRestrictionRequest();

                            restrictionReq.Success += restriction =>
                            {
                                LastLoginError = restriction.IsRestricted ? new RestrictedAccountException(restriction) : ex;
                                log.Add($@"Login failed for username {ProvidedUsername} on user retrieval ({LastLoginError.Message})!");
                                Logout();
                            };

                            restrictionReq.Failure += _ =>
                            {
                                LastLoginError = ex;
                                log.Add($@"Login failed for username {ProvidedUsername} on user retrieval ({LastLoginError.Message})!");
                                Logout();
                            };

                            PerformAsync(restrictionReq);
                        }
                        else if (ex is WebException webException && webException.Message == @"Unauthorized")
                        {
                            log.Add(@"Login no longer valid");
                            Logout();
                        }
                        else if (ex is not WebRequestFlushedException)
                        {
                            state.Value = APIState.Failing;
                        }

                        connectingDoneEvent.Set();
                    };

                    userReq.Success += me =>
                    {
                        Debug.Assert(ThreadSafety.IsUpdateThread);
                        if (connectingIdentityVersion != identityVersion)
                        {
                            connectingDoneEvent.Set();
                            return;
                        }

                        if (switchingProfile != null && me.Id != switchingProfile.ProfileUserId)
                        {
                            LastLoginError = new InvalidOperationException("The server returned a different player profile. Sign in again before playing.");
                            Logout();
                            connectingDoneEvent.Set();
                            return;
                        }

                        localUserState.SetLocalUser(me);
                        ScoreProcessingNoticeUrl = me.ScoreProcessingNoticeUrl;
                        SessionVerificationMethod = me.SessionVerificationMethod;
                        state.Value = SessionVerificationMethod == null ? APIState.Online : APIState.RequiresSecondFactorAuth;
                        livenessStopwatch.Restart();
                        failureCount = 0;
                        completeProfileSwitch();
                        connectingDoneEvent.Set();
                        wakeEvent.Set();
                    };

                    connectingDoneEvent.Reset();

                    if (!handleRequest(userReq))
                    {
                        state.Value = APIState.Failing;
                        connectingDoneEvent.Set();
                        return;
                    }

                    break;
                }
            }

            // The Success callback event is fired on the main thread, so we should wait for that to run before proceeding.
            // Without this, we will end up circulating this Connecting loop multiple times and queueing up many web requests
            // before actually going online.
            while (State.Value == APIState.Connecting && connectingIdentityVersion == identityVersion && !cancellationToken.IsCancellationRequested)
                connectingDoneEvent.Wait(500);
        }

        public void Perform(APIRequest request)
        {
            try
            {
                request.AttachAPI(this);
                request.Perform();
            }
            catch (Exception e)
            {
                // todo: fix exception handling
                request.Fail(e);
            }
        }

        public Task PerformAsync(APIRequest request) =>
            Task.Factory.StartNew(() => Perform(request), TaskCreationOptions.LongRunning);

        public void Login(string username, string password)
        {
            Debug.Assert(State.Value == APIState.Offline);

            ProvidedUsername = username;
            this.password = password;
            restrictionCheckInProgress = false;
            wakeEvent.Set();
        }

        public void AuthenticateSecondFactor(string code)
        {
            Debug.Assert(State.Value == APIState.RequiresSecondFactorAuth);

            SecondFactorCode = code;
            wakeEvent.Set();
        }

        public IHubClientConnector GetHubConnector(string clientName, string endpoint) =>
            new HubClientConnector(clientName, endpoint, this, versionHash);

        public IChatClient GetChatClient() => new WebSocketChatClient(this);

        public RegistrationRequest.RegistrationRequestErrors CreateAccount(string email, string username, string password)
        {
            Debug.Assert(State.Value == APIState.Offline);

            var req = new RegistrationRequest
            {
                Url = $@"{Endpoints.APIUrl}/users",
                Method = HttpMethod.Post,
                Username = username,
                Email = email,
                Password = password
            };

            try
            {
                req.Perform();
            }
            catch (Exception e)
            {
                try
                {
                    return JObject.Parse(req.GetResponseString().AsNonNull()).SelectToken(@"form_error", true).AsNonNull().ToObject<RegistrationRequest.RegistrationRequestErrors>();
                }
                catch
                {
                    try
                    {
                        // attempt to parse a non-form error message
                        var response = JObject.Parse(req.GetResponseString().AsNonNull());

                        string redirect = (string)response.SelectToken(@"url", false);
                        string message = (string)response.SelectToken(@"error", false);

                        if (!string.IsNullOrEmpty(redirect) || !string.IsNullOrEmpty(message))
                        {
                            return new RegistrationRequest.RegistrationRequestErrors
                            {
                                Redirect = redirect,
                                Message = message,
                            };
                        }

                        // if we couldn't deserialize the error message let's throw the original exception outwards.
                        e.Rethrow();
                    }
                    catch
                    {
                        // if we couldn't deserialize the error message let's throw the original exception outwards.
                        e.Rethrow();
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Handle a single API request.
        /// Ensures all exceptions are caught and dealt with correctly.
        /// </summary>
        /// <param name="req">The request.</param>
        /// <returns>true if the request succeeded.</returns>
        private bool handleRequest(APIRequest req)
        {
            try
            {
                req.AttachAPI(this);
                req.Perform();

                if (req.CompletionState != APIRequestCompletionState.Completed)
                    return false;

                // Reset failure count if this request succeeded.
                // torii: Interlocked porque esto corre desde los workers de la cola.
                Interlocked.Exchange(ref failureCount, 0);
                return true;
            }
            catch (HttpRequestException re)
            {
                log.Add($"{nameof(HttpRequestException)} while performing request {req}: {re.Message}");
                handleFailure();
                return false;
            }
            catch (SocketException se)
            {
                log.Add($"{nameof(SocketException)} while performing request {req}: {se.Message}");
                handleFailure();
                return false;
            }
            catch (WebException we)
            {
                log.Add($"{nameof(WebException)} while performing request {req}: {we.Message}");
                handleWebException(we);
                return false;
            }
            catch (WebRequestFlushedException wrf)
            {
                log.Add(wrf.Message);
                return false;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Error occurred while handling an API request.");
                return false;
            }
        }

        private readonly Bindable<APIState> state = new Bindable<APIState>();

        /// <summary>
        /// The current connectivity state of the API.
        /// </summary>
        public IBindable<APIState> State => state;

        public IBindable<string> UserFacingOutageMessage => userFacingOutageMessage;

        private readonly Bindable<string> userFacingOutageMessage = new Bindable<string>(string.Empty);

        private void handleWebException(WebException we)
        {
            HttpStatusCode statusCode = (we.Response as HttpWebResponse)?.StatusCode
                                        ?? (we.Status == WebExceptionStatus.UnknownError ? HttpStatusCode.NotAcceptable : HttpStatusCode.RequestTimeout);

            // special cases for un-typed but useful message responses.
            switch (we.Message)
            {
                case "Unauthorized":
                case "Forbidden":
                    statusCode = HttpStatusCode.Unauthorized;
                    break;
            }

            switch (statusCode)
            {
                case HttpStatusCode.Unauthorized:
                    Logout();
                    break;

                case HttpStatusCode.RequestTimeout:
                    handleFailure();
                    break;
            }
        }

        /// <summary>
        /// torii: ahora esto lo pueden llamar varios workers al mismo tiempo (ver
        /// processQueuedRequests), asi que el contador va con Interlocked y el corte a Failing
        /// va bajo lock. Sin el lock, tres fallas simultaneas podian entrar las tres al if y
        /// disparar tres flushQueue encimados.
        /// </summary>
        private readonly object failureLock = new object();

        private void handleFailure()
        {
            int count = Interlocked.Increment(ref failureCount);
            log.Add($@"API failure count is now {count}");

            if (count < 3)
                return;

            lock (failureLock)
            {
                // Otro worker pudo haber cortado ya y reseteado el contador.
                if (Volatile.Read(ref failureCount) < 3)
                    return;

                // OJO: el guard protege SOLO la transicion de estado. El flush va SIEMPRE.
                // El original entraba a este if en la falla 3, 4, 5... y flusheaba cada vez.
                // Al agregarle `|| state.Value == APIState.Failing` al return, con el server
                // caido y el token todavia valido pasaba esto: run() no llama a
                // processQueuedRequests salvo que el estado sea Online, y Queue() solo rechaza
                // si es Offline, no si es Failing. O sea que todo lo que el jugador pidiera
                // durante el outage se quedaba en la cola PARA SIEMPRE, sin Success ni Failure:
                // spinner eterno, sin error y sin reintentar, hasta que expirara el token.
                if (state.Value != APIState.Failing)
                    state.Value = APIState.Failing;

                flushQueue();
            }
        }

        public bool IsLoggedIn => State.Value > APIState.Offline;

        public void Queue(APIRequest request)
        {
            lock (queue)
            {
                request.AttachAPI(this);

                if (state.Value == APIState.Offline)
                {
                    request.Fail(new WebException(@"User not logged in"));
                    return;
                }

                queue.Enqueue(request);
            }

            wakeEvent.Set();
        }

        private void flushQueue(bool failOldRequests = true)
        {
            lock (queue)
            {
                var oldQueueRequests = queue.ToArray();

                queue.Clear();

                // Los que ya salieron tambien: Fail() hace WebRequest.Abort(), que corta el
                // viaje en curso. Sin esto sobreviven al flush (ver el comentario de inFlight).
                var oldInFlightRequests = inFlight.ToArray();
                inFlight.Clear();

                if (failOldRequests)
                {
                    foreach (var req in oldQueueRequests)
                        req.Fail(new WebRequestFlushedException(state.Value));

                    foreach (var req in oldInFlightRequests)
                        req.Fail(new WebRequestFlushedException(state.Value));
                }
            }
        }

        public void Logout()
        {
            // Bajo el mismo lock que handleFailure, y con salida temprana si ya estamos afuera.
            //
            // handleWebException llama aca directo desde un worker ante un 401/403. Antes de
            // paralelizar la cola eso era imposible (el unico camino desde la cola era el request
            // que corria inline en el hilo de la API), pero ahora, si al jugador le invalidan la
            // sesion con el perfil abierto, los seis requests en vuelo vuelven 401 casi juntos y
            // entran los seis aca. El setter de Bindable es read-compare-write sin sincronizar,
            // asi que los seis pasaban el comparador y disparaban el evento Online->Offline seis
            // veces; OnlineStatusNotifier lo maneja inline y su guard es un bool comun, o sea
            // seis notificaciones apiladas de "API connection interrupted". Y un worker en Logout
            // se podia solapar con otro en handleFailure, que si tomaba el lock, dejando el estado
            // final indeterminado.
            lock (failureLock)
            {
                if (state.Value == APIState.Offline)
                    return;

                identityVersion++;
                if (switchingProfile != null)
                {
                    var failed = profileSwitchFailed;
                    switchingProfile = null;
                    profileSwitchSucceeded = null;
                    profileSwitchFailed = null;
                    Schedule(() => failed?.Invoke(LastLoginError ?? new InvalidOperationException("The profile switch could not be completed.")));
                }

                password = null;
                SecondFactorCode = null;
                authentication.Clear();

                localUserState.ClearLocalUser();

                state.Value = APIState.Offline;
                flushQueue();
                connectingDoneEvent.Set();
                wakeEvent.Set();
            }
        }

        public void RefreshLocalUser()
        {
            // Torii: re-fetch the local user so live cosmetic changes (equipping an
            // aura/name colour here, or a UserUpdated broadcast for someone else)
            // re-bind everything bound to LocalUser without a relogin. Failures are
            // intentionally silent — this is a non-critical convenience refresh.
            if (state.Value != APIState.Online)
                return;

            var refreshRequest = new GetMeRequest();
            long version = identityVersion;
            int expectedUser = LocalUser.Value.Id;
            refreshRequest.Success += me => Schedule(() =>
            {
                if (state.Value != APIState.Online || version != identityVersion || me.Id != expectedUser)
                    return;

                localUserState.SetLocalUser(me);
            });
            Queue(refreshRequest);
        }

        private void completeProfileSwitch()
        {
            if (switchingProfile == null || state.Value != APIState.Online) return;
            if (LocalUser.Value.Id != switchingProfile.ProfileUserId)
            {
                LastLoginError = new InvalidOperationException("The profile identity could not be verified.");
                Logout();
                return;
            }
            var completed = profileSwitchSucceeded;
            switchingProfile = null;
            profileSwitchSucceeded = null;
            profileSwitchFailed = null;
            completed?.Invoke();
        }

        public void SwitchSubProfile(APISwitchSubProfileResponse session, Action onSuccess = null, Action<Exception> onFailure = null)
        {
            Schedule(() =>
            {
                if (state.Value != APIState.Online || switchingProfile != null || session.ProfileUserId <= 0
                    || game is OsuGame client && !client.CanSwitchPlayerProfile)
                {
                    onFailure?.Invoke(new InvalidOperationException("Return to the main menu or song select and leave any multiplayer room before switching profiles."));
                    return;
                }
                lock (queue)
                {
                    if (executingRequest is osu.Game.Online.Rooms.SubmitScoreRequest || queue.Any(r => r is osu.Game.Online.Rooms.SubmitScoreRequest))
                    {
                        onFailure?.Invoke(new InvalidOperationException("Wait for score submission to finish before switching profiles."));
                        return;
                    }
                    identityVersion++;
                    switchingProfile = session;
                    profileSwitchSucceeded = onSuccess;
                    profileSwitchFailed = onFailure;
                    password = null;
                    ProvidedUsername = session.Username;
                    SecondFactorCode = null;
                    authentication.Token.Value = new OAuthToken
                    {
                        AccessToken = session.AccessToken,
                        RefreshToken = session.RefreshToken,
                        ExpiresIn = session.ExpiresIn,
                    };
                    state.Value = APIState.Connecting;
                    flushQueue();
                    wakeEvent.Set();
                }
                Scheduler.AddDelayed(() =>
                {
                    if (switchingProfile != session) return;
                    if (state.Value == APIState.RequiresSecondFactorAuth) return;
                    LastLoginError = new TimeoutException("The profile switch timed out. Sign in again before playing.");
                    Logout();
                }, 30000);
            });
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            flushQueue();
            cancellationToken.Cancel();
            connectingDoneEvent.Set();
            wakeEvent.Set();
        }

        internal class WebRequestFlushedException : Exception
        {
            public WebRequestFlushedException(APIState state)
                : base($@"Request failed from flush operation (state {state})")
            {
            }
        }
    }

    internal class GuestUser : APIUser
    {
        public GuestUser()
        {
            Username = @"Guest";
            Id = SYSTEM_USER_ID;
        }
    }

    public enum APIState
    {
        /// <summary>
        /// We cannot login (not enough credentials).
        /// </summary>
        Offline,

        /// <summary>
        /// We are having connectivity issues.
        /// </summary>
        Failing,

        /// <summary>
        /// Waiting on second factor authentication.
        /// </summary>
        RequiresSecondFactorAuth,

        /// <summary>
        /// We are in the process of (re-)connecting.
        /// </summary>
        Connecting,

        /// <summary>
        /// We are online.
        /// </summary>
        Online
    }
}
