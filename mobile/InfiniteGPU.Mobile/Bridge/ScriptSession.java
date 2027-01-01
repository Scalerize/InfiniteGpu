package com.scalerize.tools;

import android.content.Context;
import androidx.javascriptengine.IsolateStartupParameters;
import androidx.javascriptengine.JavaScriptIsolate;
import androidx.javascriptengine.JavaScriptSandbox;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.Future;
import java.util.concurrent.CancellationException;

/** One out-of-process isolate per execution. No WebView or Java object is exposed to JavaScript. */
public final class ScriptSession {
    private boolean closed;
    private JavaScriptSandbox sandbox;
    private Future<?> pending;

    public static boolean available(Context context) {
        try {
            return JavaScriptSandbox.isSupported();
        } catch (RuntimeException | LinkageError missing) {
            return false;
        }
    }

    private synchronized void track(Future<?> operation) {
        if (closed) {
            operation.cancel(true);
            throw new CancellationException();
        }
        pending = operation;
    }

    public String run(Context context, String script) throws Exception {
        if (!available(context)) throw new UnsupportedOperationException();
        try {
            Future<JavaScriptSandbox> connecting = JavaScriptSandbox.createConnectedInstanceAsync(context);
            track(connecting);
            JavaScriptSandbox engine = connecting.get(4, TimeUnit.SECONDS);
            synchronized (this) {
                if (closed) {
                    engine.close();
                    throw new CancellationException();
                }
                sandbox = engine;
            }
            if (!engine.isFeatureSupported(JavaScriptSandbox.JS_FEATURE_ISOLATE_TERMINATION) ||
                !engine.isFeatureSupported(JavaScriptSandbox.JS_FEATURE_ISOLATE_MAX_HEAP_SIZE) ||
                !engine.isFeatureSupported(JavaScriptSandbox.JS_FEATURE_EVALUATE_WITHOUT_TRANSACTION_LIMIT))
                throw new UnsupportedOperationException();
            IsolateStartupParameters parameters = new IsolateStartupParameters();
            parameters.setMaxHeapSizeBytes(16L * 1024 * 1024);
            parameters.setMaxEvaluationReturnSizeBytes(16384);
            try (JavaScriptIsolate isolate = engine.createIsolate(parameters)) {
                Future<String> evaluation = isolate.evaluateJavaScriptAsync(script);
                track(evaluation);
                return evaluation.get(2, TimeUnit.SECONDS);
            }
        } finally {
            stop();
        }
    }

    public synchronized void stop() {
        if (closed) return;
        closed = true;
        if (pending != null) pending.cancel(true);
        if (sandbox != null) sandbox.close();
    }
}
