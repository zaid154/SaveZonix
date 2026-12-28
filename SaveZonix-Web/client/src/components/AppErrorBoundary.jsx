import React from 'react';

export default class AppErrorBoundary extends React.Component {
  constructor(props) {
    super(props);
    this.state = { hasError: false, errorMessage: '' };
  }

  static getDerivedStateFromError(error) {
    return {
      hasError: true,
      errorMessage: error?.message || 'An unexpected error occurred.'
    };
  }

  componentDidCatch(error, info) {
    if (typeof console !== 'undefined' && console.error) {
      console.error('[SaveZonix UI ErrorBoundary]', error, info);
    }
  }

  render() {
    if (this.state.hasError) {
      return (
        <div
          role="alert"
          style={{
            minHeight: '100dvh',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            padding: '24px',
            background: '#07090e',
            color: '#f8fafc'
          }}
        >
          <div
            style={{
              maxWidth: '440px',
              width: '100%',
              background: '#0f172a',
              border: '1px solid rgba(244, 63, 94, 0.35)',
              borderRadius: '18px',
              padding: '28px',
              textAlign: 'center'
            }}
          >
            <h2 style={{ margin: '0 0 10px 0', fontSize: '20px', fontWeight: 800 }}>
              Something went wrong
            </h2>
            <p style={{ margin: '0 0 20px 0', fontSize: '13.5px', color: '#94a3b8', lineHeight: 1.6 }}>
              {this.state.errorMessage}
            </p>
            <button
              type="button"
              onClick={() => window.location.reload()}
              style={{
                padding: '10px 20px',
                borderRadius: '10px',
                border: 'none',
                background: 'linear-gradient(135deg, #38bdf8 0%, #0284c7 100%)',
                color: '#030816',
                fontWeight: 800,
                cursor: 'pointer'
              }}
            >
              Reload SaveZonix
            </button>
          </div>
        </div>
      );
    }
    return this.props.children;
  }
}
