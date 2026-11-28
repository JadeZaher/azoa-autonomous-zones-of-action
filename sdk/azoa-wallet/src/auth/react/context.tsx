// `<AzoaAuthProvider>` (React 18.3-compatible): the OIDC client, session state, host events and slots. See `src/auth/AGENTS.md` §react.
import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState } from "react";
import type { ReactNode } from "react";
import { defaultMoneySlots } from "../../react/slots.js";
import type { AlertSlotProps, ButtonSlotProps } from "../../react/slots.js";
import type { ComponentType } from "react";
import type { AzoaOidcClient, AzoaPrompt, AzoaSession } from "../oidc-client.js";

export interface AuthSlots {
  Button: ComponentType<ButtonSlotProps>;
  Alert: ComponentType<AlertSlotProps>;
}

export interface AuthMessages {
  signIn: string;
  working: string;
  signedInAs: (sub: string) => string;
  failed: string;
  approvePending: string;
  approveApproved: string;
  approveRejected: string;
  approveExpired: string;
  approveUnavailable: string;
}

export const defaultAuthMessages: AuthMessages = {
  signIn: "Sign in with AZOA",
  working: "Working…",
  signedInAs: (sub) => `Signed in (${sub})`,
  failed: "Sign-in could not be completed.",
  approvePending: "Approve on your AZOA device",
  approveApproved: "Approved",
  approveRejected: "Declined on your AZOA device",
  approveExpired: "The approval request expired",
  approveUnavailable: "Checking approval status…",
};

export type AuthRedirectKind = "sign-in" | "sign-out";

export interface AzoaAuthProviderProps {
  /** Keep referentially stable (e.g. `useMemo`). */
  client: AzoaOidcClient;
  /** The host's notion of the current person; a change resets session state like a new client does. */
  subject?: string;
  /** The host navigates; the SDK never sets `location`. */
  onRedirect?: (url: string, kind: AuthRedirectKind) => void;
  onError?: (error: unknown) => void;
  messages?: Partial<AuthMessages>;
  slots?: Partial<AuthSlots>;
  children?: ReactNode;
}

export interface AzoaAuthContextValue {
  client: AzoaOidcClient;
  identity: object;
  session: AzoaSession | null;
  busy: boolean;
  error: unknown;
  messages: AuthMessages;
  slots: AuthSlots;
  signIn(options?: { prompt?: AzoaPrompt | readonly AzoaPrompt[] }): Promise<void>;
  /** Completes the redirect back (call from the redirect URI page). */
  handleCallback(url: string | URL): Promise<AzoaSession | null>;
  signOut(): Promise<void>;
}

const AuthContext = createContext<AzoaAuthContextValue | null>(null);

/** Runs a host callback; a throw is logged and never breaks SDK state. */
function callHost<Args extends unknown[]>(callback: ((...args: Args) => void) | undefined, ...args: Args): void {
  if (!callback) return;
  try {
    callback(...args);
  } catch (error) {
    console.error("azoa-sdk/auth/react: host callback threw", error);
  }
}

export function AzoaAuthProvider(props: AzoaAuthProviderProps) {
  const { client, subject, onRedirect, onError, messages, slots, children } = props;
  const identity = useMemo(() => ({}), [client, subject]);
  const [state, setState] = useState<{ identity: object; client: AzoaOidcClient; session: AzoaSession | null; busy: boolean; error: unknown }>({
    identity,
    client,
    session: client.getSession(),
    busy: false,
    error: null,
  });
  // A new person/client: reset during render so the first paint never shows the previous session.
  // The same client under a new subject still holds the previous person's session, so it is dropped, not re-read.
  if (state.identity !== identity) {
    setState({ identity, client, session: state.client === client ? null : client.getSession(), busy: false, error: null });
  }
  const committed = useRef(identity);
  useEffect(() => {
    committed.current = identity;
    return () => {
      committed.current = {};
    };
  }, [identity]);

  const run = useCallback(
    async <T,>(work: () => Promise<T>, apply: (value: T) => Partial<{ session: AzoaSession | null }>): Promise<T | null> => {
      const started = identity;
      setState((previous) => (previous.identity === started ? { ...previous, busy: true, error: null } : previous));
      try {
        const value = await work();
        if (committed.current !== started) return null;
        setState((previous) => (previous.identity === started ? { ...previous, busy: false, ...apply(value) } : previous));
        return value;
      } catch (error) {
        if (committed.current === started) {
          setState((previous) => (previous.identity === started ? { ...previous, busy: false, error } : previous));
          callHost(onError, error);
        }
        return null;
      }
    },
    [identity, onError],
  );

  const value = useMemo<AzoaAuthContextValue>(
    () => ({
      client,
      identity,
      session: state.identity === identity ? state.session : null,
      busy: state.busy,
      error: state.error,
      messages: { ...defaultAuthMessages, ...messages },
      slots: { Button: defaultMoneySlots.Button, Alert: defaultMoneySlots.Alert, ...slots },
      async signIn(options) {
        const url = await run(() => client.startSignIn(options), () => ({}));
        if (url) callHost(onRedirect, url, "sign-in");
      },
      async handleCallback(url) {
        return run(() => client.handleCallback(url), (session) => ({ session }));
      },
      async signOut() {
        const url = await run(() => client.startSignOut(), () => ({ session: null }));
        if (url) callHost(onRedirect, url, "sign-out");
      },
    }),
    [client, identity, state, messages, slots, run, onRedirect],
  );
  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}

/** The provider's value; throws outside `<AzoaAuthProvider>`. */
export function useAzoaAuth(): AzoaAuthContextValue {
  const value = useContext(AuthContext);
  if (!value) throw new Error("azoa-sdk/auth/react: components and hooks must render inside <AzoaAuthProvider>.");
  return value;
}
