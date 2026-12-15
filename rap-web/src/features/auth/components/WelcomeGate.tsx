import React, { useState } from 'react';
import { FontAwesomeIcon } from '@/components/ui/Icon';
import { faGoogle } from '@/components/ui/iconAliases';
import {
  faBolt,
  faTerminal,
  faShieldAlt,
  faBook,
  faUserCheck,
  faArrowRight,
  faSpinner,
  faExternalLinkAlt,
  faGlobe,
  faShieldHeart,
} from '@/components/ui/iconAliases';
import { shell } from '@tauri-apps/api';

interface WelcomeGateProps {
  login: () => Promise<void>;
  loginLocal: () => Promise<void>;
  isAuthenticated?: boolean;
  onDismiss?: () => void;
}

const HELP_BASE = 'https://sey56.github.io/paracore-help';

const GUIDES = [
  {
    index: '01',
    icon: faTerminal,
    title: 'Interactive C# REPL Console',
    desc: 'Query, filter and edit Revit elements on the fly, with unit-aware results in History and Analytics.',
    guide: 'REPL lessons',
    url: `${HELP_BASE}/docs/tutorials/the-repl`,
    tile: 'text-blue-500 bg-blue-500/10 border-blue-500/25 group-hover:border-blue-500/50',
    accent: 'text-blue-600 dark:text-blue-400',
    glow: 'group-hover:shadow-blue-500/10',
  },
  {
    index: '02',
    icon: faBolt,
    title: 'Gallery Scripts',
    desc: 'Save reusable tools from your local sources, add editable parameters, and run them from the Gallery.',
    guide: 'Gallery lessons',
    url: `${HELP_BASE}/docs/tutorials/more-automation`,
    tile: 'text-amber-500 bg-amber-500/10 border-amber-500/25 group-hover:border-amber-500/50',
    accent: 'text-amber-600 dark:text-amber-400',
    glow: 'group-hover:shadow-amber-500/10',
  },
  {
    index: '03',
    icon: faShieldAlt,
    title: 'BIM Watchdog Sentinels',
    desc: 'Deploy persistent checks that keep watching the model and report quality issues as you work.',
    guide: 'Sentinels guide',
    url: `${HELP_BASE}/docs/sentinels`,
    tile: 'text-emerald-500 bg-emerald-500/10 border-emerald-500/25 group-hover:border-emerald-500/50',
    accent: 'text-emerald-600 dark:text-emerald-400',
    glow: 'group-hover:shadow-emerald-500/10',
  },
];

export const WelcomeGate: React.FC<WelcomeGateProps> = ({ login, loginLocal, isAuthenticated = false, onDismiss }) => {
  const [isGoogleLoading, setIsGoogleLoading] = useState(false);
  const [isOfflineLoading, setIsOfflineLoading] = useState(false);
  const [authError, setAuthError] = useState<string | null>(null);

  const handleOpenLink = async (url: string) => {
    try {
      await shell.open(url);
    } catch (err) {
      console.error('[WelcomeGate] Failed to open link:', url, err);
    }
  };

  const handleGoogleLogin = async () => {
    setIsGoogleLoading(true);
    setAuthError(null);
    try {
      await login();
    } catch (err) {
      console.error('[WelcomeGate] Google login failed:', err);
      const error = err as { response?: { data?: { detail?: unknown } }; message?: string };
      const detail = error?.response?.data?.detail || error?.message || 'Unknown error';
      setAuthError(typeof detail === 'string' ? detail : JSON.stringify(detail));
    } finally {
      setIsGoogleLoading(false);
    }
  };

  const handleOfflineLogin = async () => {
    setIsOfflineLoading(true);
    try {
      await loginLocal();
    } catch (err) {
      console.error(err);
    } finally {
      setIsOfflineLoading(false);
    }
  };

  return (
    <div className="pc-welcome flex-1 w-full relative flex items-start justify-center p-6 lg:p-12 overflow-y-auto custom-scrollbar select-none bg-slate-50 dark:bg-slate-950 transition-colors duration-500">
      {/* Ambient background: faded grid + soft colour washes */}
      <div className="pc-welcome-grid absolute inset-0 pointer-events-none" />
      <div className="absolute top-1/4 left-1/4 w-[350px] lg:w-[520px] h-[350px] lg:h-[520px] rounded-full bg-blue-500/10 dark:bg-blue-600/10 blur-[80px] lg:blur-[120px] pointer-events-none animate-pulse" style={{ animationDuration: '8s' }} />
      <div className="absolute bottom-1/4 right-1/4 w-[350px] lg:w-[520px] h-[350px] lg:h-[520px] rounded-full bg-indigo-500/10 dark:bg-indigo-600/10 blur-[80px] lg:blur-[120px] pointer-events-none animate-pulse" style={{ animationDuration: '12s' }} />

      {/* Main shell */}
      <div className="pc-welcome-shell relative w-full max-w-5xl my-auto rounded-3xl bg-white/85 dark:bg-slate-900/80 border border-slate-200/70 dark:border-slate-700/50 shadow-2xl shadow-slate-900/5 dark:shadow-black/30 backdrop-blur-xl p-6 lg:p-10">

        {/* Brand strip */}
        <div className="pc-welcome-brand flex items-center justify-between gap-4 pb-6 mb-6 border-b border-slate-200/70 dark:border-slate-700/40">
          <div className="flex items-center gap-3 min-w-0">
            <div className="w-9 h-9 shrink-0 rounded-xl flex items-center justify-center bg-gradient-to-br from-blue-500 to-indigo-600 text-white shadow-lg shadow-blue-500/20">
              <FontAwesomeIcon icon={faShieldHeart} className="text-sm" />
            </div>
            <div className="min-w-0">
              <p className="text-sm font-bold tracking-tight text-slate-800 dark:text-white truncate">
                Paracore <span className="font-medium text-slate-400 dark:text-slate-500">Desktop</span>
              </p>
              <p className="pc-welcome-brand-sub text-[10px] font-medium uppercase tracking-[0.18em] text-slate-400 dark:text-slate-500 truncate">
                Revit automation workspace
              </p>
            </div>
          </div>
        </div>

        <div className="grid grid-cols-1 md:grid-cols-12 gap-8 lg:gap-12 items-start">
          {/* Left: product showcase + clickable feature guides */}
          <div className="pc-welcome-left md:col-span-7 flex flex-col space-y-7 min-w-0">
            <div className="pc-welcome-hero space-y-4">
              <div className="inline-flex items-center gap-2 px-3 py-1 rounded-full bg-blue-500/10 dark:bg-blue-400/10 text-blue-600 dark:text-blue-400 text-[11px] font-semibold tracking-wide border border-blue-500/20">
                <span className="w-1.5 h-1.5 rounded-full bg-blue-500" />
                Live REPL · Gallery scripts
              </div>
              <h2 className="pc-welcome-title text-3xl lg:text-[2.5rem] font-semibold text-slate-800 dark:text-white tracking-tight leading-tight">
                Welcome to <span className="text-transparent bg-clip-text bg-gradient-to-r from-blue-500 to-indigo-500 dark:from-blue-400 dark:to-indigo-400">Paracore</span>
              </h2>
              <p className="pc-welcome-intro text-sm text-slate-500 dark:text-slate-400 leading-relaxed max-w-md">
                Explore Revit with a live C# REPL. Turn what works into Gallery scripts with editable parameters.
              </p>
            </div>

            {/* Guides */}
            <div className="pc-welcome-guides space-y-3">
              <div className="pc-welcome-guides-head flex items-center gap-3">
                <span className="text-[10px] font-bold uppercase tracking-[0.2em] text-slate-400 dark:text-slate-500">Explore the platform</span>
                <span className="h-px flex-1 bg-slate-200/80 dark:bg-slate-700/50" />
              </div>

              <div className="grid grid-cols-1 gap-2.5">
                {GUIDES.map((cap) => (
                  <button
                    key={cap.index}
                    type="button"
                    onClick={() => handleOpenLink(cap.url)}
                    title={`Open the ${cap.guide.toLowerCase()} in the help centre`}
                    className={`pc-welcome-card group relative w-full text-left flex gap-4 p-3.5 rounded-2xl border border-slate-200/70 dark:border-slate-700/50 bg-white/50 dark:bg-slate-800/25 hover:-translate-y-0.5 hover:bg-white dark:hover:bg-slate-800/50 hover:border-slate-300 dark:hover:border-slate-600 hover:shadow-lg ${cap.glow} transition-all duration-300 cursor-pointer`}
                  >
                    <div className={`pc-welcome-card-icon w-11 h-11 rounded-xl flex items-center justify-center shrink-0 border transition-transform duration-300 group-hover:scale-105 ${cap.tile}`}>
                      <FontAwesomeIcon icon={cap.icon} className="text-base" />
                    </div>
                    <div className="min-w-0 flex-1 space-y-1">
                      <div className="flex items-baseline gap-2">
                        <span className="font-mono text-[10px] text-slate-300 dark:text-slate-600">{cap.index}</span>
                        <h4 className="text-[13px] font-semibold text-slate-800 dark:text-slate-100 tracking-tight">
                          {cap.title}
                        </h4>
                      </div>
                      <p className="pc-welcome-card-desc text-xs text-slate-500 dark:text-slate-400 leading-normal">
                        {cap.desc}
                      </p>
                      <span className={`inline-flex items-center gap-1.5 text-[11px] font-semibold ${cap.accent}`}>
                        View {cap.guide.toLowerCase()}
                        <FontAwesomeIcon icon={faArrowRight} className="text-[9px] transition-transform duration-300 group-hover:translate-x-1" />
                      </span>
                    </div>
                    <FontAwesomeIcon
                      icon={faExternalLinkAlt}
                      className="absolute top-3.5 right-3.5 text-[10px] text-slate-300 dark:text-slate-600 opacity-0 group-hover:opacity-100 transition-opacity duration-300"
                    />
                  </button>
                ))}
              </div>
            </div>

            {/* Quick link */}
            <div className="pc-welcome-foot pt-4 border-t border-slate-200/60 dark:border-slate-700/40">
              <button
                type="button"
                onClick={() => handleOpenLink(HELP_BASE)}
                className="group inline-flex items-center gap-2 text-xs font-semibold text-slate-500 dark:text-slate-400 hover:text-blue-600 dark:hover:text-blue-400 tracking-wide transition-colors"
              >
                <FontAwesomeIcon icon={faBook} className="text-sm" />
                Browse the full documentation
                <FontAwesomeIcon icon={faArrowRight} className="text-[10px] transition-transform duration-300 group-hover:translate-x-1" />
              </button>
            </div>
          </div>

          {/* Right: session panel */}
          <div className="pc-welcome-right md:col-span-5 md:pt-8">
            <div className="pc-welcome-panel rounded-3xl bg-slate-100/70 dark:bg-slate-800/35 border border-slate-200/70 dark:border-slate-700/50 p-6 lg:p-7 flex flex-col space-y-5 shadow-inner shadow-white/40 dark:shadow-black/10">
              {isAuthenticated ? (
                <>
                  <div className="flex items-center gap-3">
                    <div className="w-10 h-10 rounded-xl flex items-center justify-center bg-emerald-500/10 text-emerald-500 border border-emerald-500/20">
                      <FontAwesomeIcon icon={faShieldHeart} className="text-base" />
                    </div>
                    <div className="space-y-0.5">
                      <h3 className="text-sm font-semibold text-slate-800 dark:text-slate-100 tracking-tight">Workspace Active</h3>
                      <p className="text-[11px] text-slate-400 dark:text-slate-500">You're signed in and ready.</p>
                    </div>
                  </div>
                  <p className="text-xs text-slate-500 dark:text-slate-400 leading-relaxed">
                    Return to your automations whenever you're set.
                  </p>
                  {onDismiss && (
                    <button
                      type="button"
                      onClick={onDismiss}
                      className="pc-sheen group relative w-full h-12 rounded-xl flex items-center justify-center gap-3 bg-gradient-to-r from-blue-600 to-indigo-600 hover:from-blue-500 hover:to-indigo-500 text-white font-bold text-xs tracking-wide shadow-lg shadow-blue-500/20 active:scale-[0.98] transition-all cursor-pointer overflow-hidden"
                    >
                      Back to Workspace
                      <FontAwesomeIcon
                        icon={faArrowRight}
                        className="absolute right-4 text-xs opacity-0 group-hover:opacity-100 group-hover:translate-x-1 transition-all duration-300"
                      />
                    </button>
                  )}
                </>
              ) : (
                <>
                  {/* Decorative REPL preview */}
                  <div className="pc-welcome-preview rounded-xl border border-slate-900/10 dark:border-black/40 bg-slate-900 dark:bg-black/40 p-3 font-mono text-[10px] leading-relaxed shadow-lg shadow-slate-900/10">
                    <div className="flex items-center gap-1.5 mb-2">
                      <span className="w-2 h-2 rounded-full bg-rose-400/80" />
                      <span className="w-2 h-2 rounded-full bg-amber-400/80" />
                      <span className="w-2 h-2 rounded-full bg-emerald-400/80" />
                      <span className="ml-auto text-[9px] uppercase tracking-widest text-slate-500">REPL</span>
                    </div>
                    <p className="text-slate-300"><span className="text-emerald-400">›</span> GetElements&lt;Wall&gt;()</p>
                    <p className="text-slate-400">  142 walls · 0.3 s</p>
                  </div>

                  <div className="space-y-1">
                    <h3 className="text-sm font-semibold text-slate-800 dark:text-slate-100 tracking-tight">Establish session</h3>
                    <p className="text-xs text-slate-400 dark:text-slate-500 leading-normal">
                      Choose how to initialise your workspace for this Revit session.
                    </p>
                  </div>

                  <div className="flex flex-col gap-2.5">
                    <button
                      type="button"
                      disabled={isGoogleLoading || isOfflineLoading}
                      onClick={handleGoogleLogin}
                      className="pc-sheen group relative w-full h-12 rounded-xl flex items-center justify-center gap-3 bg-gradient-to-r from-blue-600 to-indigo-600 hover:from-blue-500 hover:to-indigo-500 text-white font-bold text-xs tracking-wide shadow-lg shadow-blue-500/20 active:scale-[0.98] disabled:opacity-50 transition-all cursor-pointer overflow-hidden"
                    >
                      {isGoogleLoading ? (
                        <FontAwesomeIcon icon={faSpinner} spin className="text-sm" />
                      ) : (
                        <FontAwesomeIcon icon={faGoogle} className="text-sm" />
                      )}
                      {isGoogleLoading ? 'Connecting...' : 'Sign in with Google'}
                      <FontAwesomeIcon
                        icon={faArrowRight}
                        className="absolute right-4 text-xs opacity-0 group-hover:opacity-100 group-hover:translate-x-1 transition-all duration-300"
                      />
                    </button>

                    <button
                      type="button"
                      disabled={isGoogleLoading || isOfflineLoading}
                      onClick={handleOfflineLogin}
                      className="group relative w-full h-12 rounded-xl flex items-center justify-center gap-3 bg-white dark:bg-slate-800/70 hover:bg-slate-50 dark:hover:bg-slate-700/70 text-slate-700 dark:text-slate-200 font-bold text-xs tracking-wide border border-slate-300/60 dark:border-slate-600/60 active:scale-[0.98] disabled:opacity-50 transition-all cursor-pointer overflow-hidden"
                    >
                      {isOfflineLoading ? (
                        <FontAwesomeIcon icon={faSpinner} spin className="text-xs" />
                      ) : (
                        <FontAwesomeIcon icon={faUserCheck} className="text-xs" />
                      )}
                      {isOfflineLoading ? 'Starting...' : 'Continue Offline'}
                      <FontAwesomeIcon
                        icon={faArrowRight}
                        className="absolute right-4 text-xs opacity-0 group-hover:opacity-100 group-hover:translate-x-1 transition-all duration-300"
                      />
                    </button>
                  </div>

                  {authError && (
                    <div className="p-3 rounded-xl bg-red-50 dark:bg-red-950/30 border border-red-200 dark:border-red-900/50 text-red-600 dark:text-red-400 text-xs font-medium">
                      {authError}
                    </div>
                  )}

                  <div className="pc-welcome-notes space-y-2.5 pt-1 text-[11px] text-slate-400 dark:text-slate-500 leading-normal">
                    <div className="flex gap-2.5">
                      <FontAwesomeIcon icon={faGlobe} className="text-blue-500/70 mt-0.5 shrink-0" />
                      <p><span className="font-semibold text-slate-500 dark:text-slate-400">Cloud:</span> sync your workspace and use AI Agent features.</p>
                    </div>
                    <div className="flex gap-2.5">
                      <FontAwesomeIcon icon={faUserCheck} className="text-slate-400 mt-0.5 shrink-0" />
                      <p><span className="font-semibold text-slate-500 dark:text-slate-400">Offline:</span> local sources, full script runner, Sentinels and REPL.</p>
                    </div>
                  </div>
                </>
              )}
            </div>
          </div>
        </div>
      </div>
    </div>
  );
};
