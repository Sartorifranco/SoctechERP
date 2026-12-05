import 'dart:convert';
import 'dart:io';

import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:soctech_frontend/project_costs_screen.dart';

/// Widget tests replace [HttpClient] with a stub that answers 400.
/// The cost screen calls the API, so this zone restores the real client.
/// [HttpOverrides.createHttpClient] on the base class returns the real
/// implementation directly (Dart SDK lib/_http/overrides.dart).
class _RealHttpOverrides extends HttpOverrides {
  @override
  HttpClient createHttpClient(SecurityContext? context) {
    return super.createHttpClient(context);
  }
}

/// Runs [ProjectCostsScreen] against the API on localhost:5064.
/// A subcontract whose agreed amount is negative must be refused, and the
/// figure the screen shows for that project must stay the same.
const base = 'http://127.0.0.1:5064/api';

void main() {
  testWidgets(
    'negative subcontract does not lower the project cost shown on the cost screen',
    (tester) async {
      final previousOnError = FlutterError.onError;
      FlutterError.onError = (details) {
        if (details.exceptionAsString().contains('A RenderFlex overflowed')) {
          return;
        }
        previousOnError?.call(details);
      };
      addTearDown(() => FlutterError.onError = previousOnError);

      await HttpOverrides.runWithHttpOverrides(() async {
        final stamp = DateTime.now().microsecondsSinceEpoch.toString();
        final projectName = 'Obra Costo $stamp';

        late String projectId;
        late String contractorId;
        await tester.runAsync(() async {
          final projectRes = await http.post(
            Uri.parse('$base/Projects'),
            headers: {'Content-Type': 'application/json'},
            body: json.encode({
              'name': projectName,
              'address': 'Calle Falsa 123',
              'isActive': true,
            }),
          );
          expect(projectRes.statusCode, 201, reason: projectRes.body);
          projectId = json.decode(projectRes.body)['id'] as String;

          final contractorRes = await http.post(
            Uri.parse('$base/Contractors'),
            headers: {'Content-Type': 'application/json'},
            body: json.encode({
              'name': 'Contratista $stamp',
              'trade': 'Electricista',
              'cuit': stamp,
              'isActive': true,
            }),
          );
          expect(contractorRes.statusCode, 201, reason: contractorRes.body);
          contractorId = json.decode(contractorRes.body)['id'] as String;
        });

        Future<http.Response> postJob(num amount, String description) {
          return http.post(
            Uri.parse('$base/Contractors/jobs'),
            headers: {'Content-Type': 'application/json'},
            body: json.encode({
              'contractorId': contractorId,
              'projectId': projectId,
              'description': description,
              'agreedAmount': amount,
              'isPaid': false,
            }),
          );
        }

        await tester.runAsync(() async {
          final positive = await postJob(80000, 'Instalacion real');
          expect(positive.statusCode, 200, reason: positive.body);
        });

        final before = await _shownTotal(tester, projectName);

        late http.Response negative;
        await tester.runAsync(() async {
          negative = await postJob(-150000.50, 'Ajuste negativo');
        });

        final after = await _shownTotal(tester, projectName);

        expect(
          negative.statusCode == 400 && after == before,
          isTrue,
          reason:
              'status=${negative.statusCode} body=${negative.body} before=$before after=$after',
        );
      }, _RealHttpOverrides());
    },
    timeout: const Timeout(Duration(minutes: 2)),
  );
}

Future<String> _shownTotal(WidgetTester tester, String projectName) async {
  await tester.pumpWidget(const SizedBox.shrink());
  await tester.pumpWidget(MaterialApp(home: ProjectCostsScreen(key: UniqueKey())));
  await tester.pump();
  await tester.runAsync(() async {
    await Future<void>.delayed(const Duration(seconds: 1));
  });

  for (var i = 0; i < 20; i++) {
    await tester.pump();
    final stillLoading = find.byType(CircularProgressIndicator).evaluate().isNotEmpty;
    if (!stillLoading && find.byType(ListView).evaluate().isNotEmpty) {
      break;
    }
    await tester.runAsync(() async {
      await Future<void>.delayed(const Duration(milliseconds: 200));
    });
  }

  final list = find.byType(ListView);
  expect(list, findsOneWidget);
  for (var i = 0; i < 40 && find.text(projectName).evaluate().isEmpty; i++) {
    await tester.drag(list, const Offset(0, -500));
    await tester.pump();
  }

  expect(find.text(projectName), findsOneWidget);
  final header = find.ancestor(of: find.text(projectName), matching: find.byType(Row)).first;
  final texts = tester
      .widgetList<Text>(find.descendant(of: header, matching: find.byType(Text)))
      .map((text) => text.data)
      .whereType<String>()
      .toList();
  expect(texts, contains(projectName));
  return texts.last;
}
